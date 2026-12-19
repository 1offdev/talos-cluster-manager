using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Manager;

internal sealed class WorkerAutoscaler(IDbContextFactory<Store> factory, Scratch scratch, Vault vault,
    ITools tools, ILogger<WorkerAutoscaler> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(45));
        do
        {
            try
            {
                await using var db = await factory.CreateDbContextAsync(stoppingToken);
                var ids = await db.Database.SqlQueryRaw<int>("""
                    SELECT DISTINCT p.JobId AS Value FROM WorkerPolicies p JOIN Jobs j ON j.Id=p.JobId WHERE j.Status='Complete'
                    """).ToArrayAsync(stoppingToken);
                await Parallel.ForEachAsync(ids, new ParallelOptions { CancellationToken = stoppingToken, MaxDegreeOfParallelism = 2 },
                    async (id, ct) =>
                    {
                        try { await Scan(id, ct); }
                        catch (Exception e) when (!ct.IsCancellationRequested)
                        {
                            logger.LogWarning("Worker demand check skipped for job {Id}. {Reason}", id, OperationLog.Reason(e));
                        }
                    });
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Automatic worker checks unavailable. {Reason}", OperationLog.Reason(e));
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task Scan(int id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var reviewed = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == id && j.Status == "Complete", ct);
        if (reviewed == null) return;
        var policies = await WorkerPolicy.Read(db, id, ct);
        if (policies.Length == 0) return;
        var groups = WorkerPolicy.Eligible(reviewed.Plan).ToDictionary(g => g.Name);
        var now = DateTimeOffset.UtcNow;
        bool NeedsProbe(WorkerPolicy policy) => groups.TryGetValue(policy.Pool, out var group) &&
            group.Count < policy.Ceiling && now >= DateTimeOffset.FromUnixTimeSeconds(policy.LastQueue).AddMinutes(policy.Cooldown);
        using var report = reviewed.Nodes.Length < 25 && policies.Any(NeedsProbe) ? await Pending(reviewed, ct) : null;
        var observations = policies.ToDictionary(p => p, p =>
            Evaluate(reviewed, groups.GetValueOrDefault(p.Pool), p, report, now));

        // Never keep a database lock during network I/O. Revalidate membership,
        // approval revision and job availability inside the writer transaction.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var job = await db.Jobs.SingleAsync(j => j.Id == id, ct);
        if (DateTimeOffset.UtcNow - now > TimeSpan.FromSeconds(30) ||
            job.Status != "Complete" || job.Intent != reviewed.Intent || job.Resources != reviewed.Resources ||
            job.Updated != reviewed.Updated || job.Plan.Window != null || job.Plan.Maintenance != null) return;
        foreach (var policy in await WorkerPolicy.Read(db, id, ct))
        {
            if (!observations.TryGetValue(policy, out var observation)) continue;
            var (message, candidate, queue) = observation;
            if (queue)
            {
                try
                {
                    await IntegrationWorker.RequireIdle(db, id);
                    var scale = new WorkerScale(policy.Pool == "" ? null : policy.Pool, 1);
                    ConsoleService.PrepareMaintenance(job, reviewed, MaintenanceAction.AddWorker, null, job.Name, true,
                        "system:autoscaler", scale: scale);
                    Audit.Step(db, job, "autoscaler", $"Sustained pod CPU or memory shortage · {WorkerPolicy.Label(policy.Pool)} · {job.Plan.Maintenance!.Description}");
                    await db.SaveChangesAsync(ct);
                }
                catch (SafeError)
                {
                    queue = false;
                    message = "Blocked. Check integration activity and worker prerequisites.";
                }
            }
            var stamp = now.ToUnixTimeSeconds();
            await db.Database.ExecuteSqlAsync($"""
                UPDATE WorkerPolicies SET State={message},CheckedAt={stamp},Candidate={(queue ? null : candidate)},
                    LastPod={(queue ? candidate : policy.LastPod)},LastQueue={(queue ? stamp : policy.LastQueue)}
                    WHERE JobId={id} AND Pool={policy.Pool} AND Revision={policy.Revision}
                """, ct);
            if (queue) break;
        }
        await tx.CommitAsync(ct);
    }

    private static (string Message, string? Candidate, bool Queue) Evaluate(Job job, WorkerGroup? group, WorkerPolicy policy,
        JsonDocument? report, DateTimeOffset now)
    {
        if (group == null || WorkerPolicy.Shape(job.Plan, group) != policy.Template)
            return ("Group changed. Disable and review the policy.", null, false);
        if (group.Count >= policy.Ceiling || job.Nodes.Length >= 25) return ("Worker or cluster limit reached", null, false);
        if (policy.LastQueue != 0 && now < DateTimeOffset.FromUnixTimeSeconds(policy.LastQueue).AddMinutes(policy.Cooldown))
            return ("Cooling down after a request", null, false);
        if (report == null) return ("Unavailable. Check Kubernetes access.", null, false);
        var matches = report.RootElement.GetProperty("items").EnumerateArray().Select(p => WorkerDemand.Match(p, group, now))
            .OfType<Guid>().Order().Select(g => g.ToString("N")).ToArray();
        if (matches.Length == 0) return ("No matching demand in sample", null, false);
        if (matches.Contains(policy.LastPod))
            return ("Previous pod still waiting. Check scheduling constraints.", null, false);
        var elapsed = now.ToUnixTimeSeconds() - policy.CheckedAt;
        if (elapsed is >= 30 and <= 120 && policy.Candidate != null && matches.Contains(policy.Candidate) &&
            new DateTimeOffset(DateTime.SpecifyKind(job.Updated, DateTimeKind.Utc)).ToUnixTimeSeconds() < policy.CheckedAt)
            return ("Queued one worker", policy.Candidate, true);
        return ("Confirming sustained demand", matches[0], false);
    }

    private async Task<JsonDocument?> Pending(Job job, CancellationToken ct)
    {
        var dir = Directory.CreateDirectory(Path.Combine(scratch.Root, "talos-job-demand-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "kubeconfig"), vault.Open($"kubeconfig-{job.Id}", job.Kubeconfig!), ct);
            var result = await tools.Run("kubectl", ["--kubeconfig", "kubeconfig", "--server", $"https://{job.Vip}:6443",
                "--cache-dir", Path.Combine(dir, "cache"), "--request-timeout=8s", "get",
                "--raw=/api/v1/pods?limit=100&fieldSelector=status.phase%3DPending"], ct, cwd: dir, seconds: 12);
            if (result.Code != 0) return null;
            var document = JsonDocument.Parse(result.Output);
            if (document.RootElement.ValueKind == JsonValueKind.Object &&
                document.RootElement.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Array)
                return document;
            document.Dispose();
            return null;
        }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
        finally { Directory.Delete(dir, true); }
    }
}
