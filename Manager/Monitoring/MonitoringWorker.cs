using System.Net;
using Microsoft.EntityFrameworkCore;

namespace Manager;

// Run independently from circuits. Only complete clusters are sampled.
// Observations shared with the dashboard are deduplicated by sample timestamp.
public sealed class MonitoringWorker(IDbContextFactory<Store> factory, ObservationMonitor monitor, Vault vault,
    ILogger<MonitoringWorker> logger, OperationLog? log = null) : BackgroundService
{
    // Keep one failure state per active cluster. Unchanged outages should not flood the log.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<int, string> failures = new();

    private void Problem(string message)
    {
        if (log == null) logger.LogWarning("{Warning}", message);
        else log.Write(LogLevel.Warning, "Monitoring", message);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var client = AlertWebhook.CreateClient();
        await Task.WhenAll(Repeat("Cluster scan", Scan, 30, stoppingToken),
            Repeat("Notification queue", ct => AlertWebhook.Dispatch(factory, vault, client, ct, log), 15, stoppingToken));
    }

    private async Task Repeat(string name, Func<CancellationToken, Task> action, int seconds, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(seconds));
        var unavailable = false;
        do
        {
            try
            {
                await action(ct);
                if (unavailable) log?.Write(LogLevel.Information, "Monitoring", $"{name} recovered.");
                unavailable = false;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                if (!unavailable) Problem($"{name} failed. Retrying next cycle. {OperationLog.Reason(ex)}");
                unavailable = true;
            }
        } while (await timer.WaitForNextTickAsync(ct));
    }

    internal async Task Scan(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await Alerts.Clean(db, ct);
        var ids = await db.Jobs.Where(j => j.Status == "Complete").Select(j => j.Id).ToArrayAsync(ct);
        monitor.ForgetInactiveIntegrations(ids);
        foreach (var inactive in failures.Keys.Except(ids)) failures.TryRemove(inactive, out _);
        log?.Write(LogLevel.Debug, "Monitoring", $"Scanning {ids.Length} completed deployments.");
        await Parallel.ForEachAsync(ids, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = 2 },
            async (id, token) =>
            {
                string? clusterFailure = null, integrationFailure = null;
                try
                {
                    ClusterObservation? sample = null;
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(75));
                    bool? integrationIssue = null;
                    async Task CollectCluster()
                    {
                        try { sample = await monitor.Read(id, timeout.Token); }
                        catch (Exception ex) when (!token.IsCancellationRequested)
                        {
                            clusterFailure = $"Cluster sample unavailable. Check API connectivity and credentials. {OperationLog.Reason(ex)}";
                        }
                    }
                    async Task CollectIntegrations()
                    {
                        try { integrationIssue = await monitor.ScanIntegrations(id, timeout.Token); }
                        catch (Exception ex) when (!token.IsCancellationRequested)
                        {
                            integrationFailure = $"Integration health unavailable. Check database access and tools. {OperationLog.Reason(ex)}";
                        }
                    }
                    await Task.WhenAll(CollectCluster(), CollectIntegrations());
                    if (sample != null)
                        log?.Write(LogLevel.Debug, "Monitoring", $"Job {id} · Available sources. Kubernetes {sample.Readiness != null}, vCenter {sample.Hosts != null}, Talos {sample.Services != null}.");
                    await using var current = await factory.CreateDbContextAsync(token);
                    await Alerts.EvaluateJob(current, id, sample, token, integrationIssue);
                    if (sample?.Hosts?.Machines is { Length: > 0 } machines)
                    {
                        var job = await current.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == id && j.Status == "Complete", token);
                        if (job == null || job.Updated > sample.Checked) return;
                        var nodes = job.Nodes;
                        if (machines.Length == nodes.Length && machines.All(m => m.Identity != null))
                            await ConsoleService.RecordNodes(current, job, machines.Select(m => m.Identity!).ToArray(), token);
                    }
                }
                catch (Exception ex) when (!token.IsCancellationRequested)
                {
                    clusterFailure = $"Could not reconcile monitoring state. Check inventory and database access. {OperationLog.Reason(ex)}";
                }
                var problem = clusterFailure ?? integrationFailure;
                if (problem == null)
                {
                    if (failures.TryRemove(id, out _))
                        log?.Write(LogLevel.Information, "Monitoring", $"Job {id} · Monitoring recovered.");
                }
                else if (!failures.TryGetValue(id, out var previous) || previous != problem)
                {
                    failures[id] = problem;
                    Problem($"Job {id} · {problem}");
                }
            });
    }
}

internal static partial class AlertWebhook
{
    private record Delivery(long Id, int JobId, string Name, string Code, string Event, long NextAttempt,
        long Opened, long? Resolved, int Attempts, string Endpoint, string Format);

    internal static Uri Validate(string url)
    {
        if (url.Length > 2048 || !Uri.TryCreate(url, UriKind.Absolute, out var endpoint) ||
            endpoint.Scheme != Uri.UriSchemeHttps || endpoint.Fragment != "" || endpoint.UserInfo != "" ||
            endpoint.IsLoopback || endpoint.HostNameType != UriHostNameType.Dns ||
            !endpoint.IdnHost.Contains('.') || endpoint.IdnHost.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
            throw new SafeError("Use an HTTPS webhook with a fully qualified DNS name, without user information or a fragment.");
        return endpoint;
    }

    // One sender per manager. Retry transient failures with the same idempotency key.
    // Membership and content of an alert are confined to fixed labels and the cluster name.
    internal static async Task Dispatch(IDbContextFactory<Store> factory, Vault vault, HttpClient client, CancellationToken ct, OperationLog? log = null)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        for (int i = 0; i < 8; i++)
        {
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var item = await db.Database.SqlQuery<Delivery>($"""
                SELECT q.Id, n.JobId,
                    CASE WHEN j.Status='Destroyed' AND json_valid(j.Intent) THEN coalesce(json_extract(j.Intent,'$.Name'),j.Name)
                         ELSE j.Name END AS Name, n.Code, q.Event, q.NextAttempt, n.Opened, n.Resolved, q.Attempts, s.Endpoint,
                    COALESCE(json_extract(s.Settings, '$.Format'), 'JSON') AS Format
                FROM WebhookQueue q JOIN Notifications n ON q.AlertId=n.Id JOIN Jobs j ON n.JobId=j.Id
                CROSS JOIN NotificationSettings s
                WHERE s.Endpoint IS NOT NULL AND (j.Status!='Destroyed' OR q.Event='activity') AND q.State='Pending' AND q.NextAttempt<={now}
                  AND NOT EXISTS (SELECT 1 FROM WebhookQueue prev WHERE prev.AlertId=q.AlertId AND prev.Id<q.Id AND prev.State='Pending')
                ORDER BY q.NextAttempt, q.Id LIMIT 1
                """).SingleOrDefaultAsync(ct);
            if (item == null) return;
            var state = "Pending";
            string detail;
            try
            {
                if (item.Event == "activity" && (ActivityNotifications.Description(item.Code) == null ||
                    !System.Text.RegularExpressions.Regex.IsMatch(item.Name, @"\A[a-z][a-z0-9-]{1,30}[a-z0-9]\z")))
                    throw new SafeError("Unknown activity or invalid cluster name.");
                var destination = WebhookDestination.Open(vault, item.Endpoint);
                var key = $"talos-{item.Id}-{item.Opened}";
                var at = DateTimeOffset.FromUnixTimeSeconds(item.Event == "resolved" ? item.Resolved!.Value : item.Opened);
                var status = await Send(client, destination, new(key, item.Name, item.Code, item.Event, at), item.Format, ct);
                detail = $"HTTP {(int)status}. {Advice(status)}";
                if ((int)status is >= 200 and < 300) state = "Delivered";
                else if ((int)status < 500 && status is not (HttpStatusCode.TooManyRequests or HttpStatusCode.RequestTimeout))
                    state = "Failed";
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // Request exceptions may contain secret URLs. Use only transport categories.
                detail = OperationLog.Reason(ex);
            }
            if (state == "Pending" && item.Attempts >= 2) state = "Failed";
            var next = now + 30 * (1 << item.Attempts);
            var outcome = state == "Pending" ? "retry scheduled" : state == "Delivered" ? "accepted" : "failed";
            log?.Write(state == "Delivered" ? LogLevel.Debug : LogLevel.Warning, "Notifications",
                $"Job {item.JobId} · Webhook attempt {item.Attempts + 1} {outcome}. {detail}");
            await db.Database.ExecuteSqlAsync($"""
                UPDATE WebhookQueue SET Attempts=Attempts+1, State={state}, NextAttempt={next}
                WHERE Id={item.Id} AND State='Pending'
                """, ct);
        }
    }
}
