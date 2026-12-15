using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Manager;

public partial class ConsoleService
{
    private static void RequireMachineState(Job job, Job reviewed)
    {
        UpgradeIntent.Validate(job);
        if (job.Status is not ("Complete" or "Config paused") || job.Updated != reviewed.Updated ||
            job.Status != reviewed.Status || job.Intent != reviewed.Intent || job.Resources != reviewed.Resources)
            throw new SafeError("Cluster state changed. Refresh and inspect the VM again.");
    }

    internal async Task<MachineView> InspectMachine(Job reviewed, string vmId, CancellationToken ct)
    {
        await using var db = await Authorized();
        var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == reviewed.Id, ct);
        RequireMachineState(job, reviewed);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(3));
        var view = await new MachineConfig(machineTools, dispatcher, vault, scratch).Inspect(db, job, vmId, limit.Token);
        await using var check = await Authorized();
        return view;
    }

    internal async Task ChangeMachine(Job reviewed, MachineView view, string key, string value, string confirmation,
        MachineVersion? rollback = null)
    {
        await using var db = await Authorized();
        if (confirmation != (rollback == null ? view.Name : $"ROLLBACK {view.Name}"))
            throw new SafeError("Type the exact confirmation shown for this VM.");
        if (reviewed.Status == "Config paused")
        {
            if (rollback != null) throw new SafeError("Resolve the paused operation first.");
            // Re-read the live resource. Acknowledging an uncertain outcome never issues another patch.
            var latest = await InspectMachine(reviewed, view.VmId, default);
            var state = await db.Jobs.SingleAsync(j => j.Id == reviewed.Id);
            RequireMachineState(state, reviewed);
            if (latest.Pending == null || latest.Pending != view.Pending ||
                latest.VmId != view.VmId || latest.Current.Digest != view.Current.Digest)
                throw new SafeError("Configuration changed again. Review the live version.");
            var changed = latest.Pending.Before != latest.Current.Digest;
            await MachineLedger.Finish(db, vault, state, latest,
                changed ? "Administrator acknowledged current configuration" : "No change observed after interruption", changed);
            return;
        }
        await using var tx = await db.Database.BeginTransactionAsync();
        await RequireAccess(db, reviewed.Id, ClusterAction.None);
        await IntegrationWorker.RequireIdle(db, reviewed.Id);
        var job = await db.Jobs.SingleAsync(j => j.Id == reviewed.Id);
        RequireMachineState(job, reviewed);
        var node = job.Nodes.SingleOrDefault(n => n.Id == view.VmId && n.Name == view.Name);
        if (node == null || view.Pending != null) throw new SafeError("Inspect the target VM again.");
        var history = await MachineLedger.Read(db, vault, job, node);
        var edit = rollback == null
            ? new MachineEdit(view.VmId, view.Current.Digest, key, value)
            : new MachineEdit(view.VmId, view.Current.Digest, null, null, rollback);
        // Derive replacements from the persisted history, independently of the preview.
        var changes = edit.Review(view.Current, history);
        var payload = vault.Seal("edit-" + job.Id, JsonSerializer.Serialize(edit));
        await db.Database.ExecuteSqlAsync($"INSERT INTO MachineEdits VALUES ({job.Id}, {payload})");
        var operation = rollback == null ? $"Update {key} label on {view.Name}" :
            $"Roll back labels on {view.Name} to {rollback.ShortDigest} · {string.Join(", ", changes.Select(c => c.Key))}";
        await Audit.Write(db, "admin", "Approval", operation, job.Id);
        job.Status = "Config queued";
        job.Step = $"Waiting to validate · {operation}";
        job.Record(job.Step);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }
}

internal sealed class MachineWorker(IDbContextFactory<Store> factory, MachineConfig config, Vault vault,
    ILogger<MachineWorker> logger, OperationLog? log = null) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var unavailable = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var ran = await Next(stoppingToken);
                if (unavailable) log?.Write(LogLevel.Information, "Machines", "Machine configuration queue recovered.");
                unavailable = false;
                if (ran) continue;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                if (!unavailable)
                {
                    const string warning = "Machine configuration worker failed. Check database access.";
                    if (log == null) logger.LogError(warning);
                    else log.Write(LogLevel.Error, "Machines", warning + " " + OperationLog.Reason(ex));
                    unavailable = true;
                }
            }
            await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);
        }
    }

    internal async Task<bool> Next(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var job = await db.Jobs.Where(j => j.Status == "Config queued" || j.Status == "Configuring")
            .OrderBy(j => j.Id).FirstOrDefaultAsync(ct);
        if (job == null) return false;
        var reference = log?.Write(LogLevel.Debug, "Machines", $"Job {job.Id} · Checking machine configuration request.");
        var reason = "The manager stopped before the operation was confirmed.";
        if (job.Status == "Config queued")
        {
            job.Status = "Configuring";
            job.Step = "Validating, patching and verifying Talos configuration";
            job.Record(job.Step);
            await db.SaveChangesAsync(ct);
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromMinutes(5));
                var view = await config.Inspect(db, job, null, limit.Token, true);
                var result = view.Pending!.Rollback is { } target
                    ? $"Verified label rollback to {target.ShortDigest}"
                    : $"Verified {view.Pending.Key} change";
                await MachineLedger.Finish(db, vault, job, view, result, true);
                log?.Write(LogLevel.Information, "Machines", $"Job {job.Id} · Machine configuration verified.", reference);
                return true;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                reason = ex is SafeError ? ex.Message : "Could not confirm the change.";
                // Reload after a possible uncertain commit. An already committed change stays complete.
                await db.Entry(job).ReloadAsync(ct);
                if (job.Status != "Configuring") return true;
            }
        }
        job.Status = "Config paused";
        job.Step = "Machine configuration needs review";
        job.Error = $"{reason} Inspect the VM and verify active and persistent settings before acknowledging. No automatic retry.";
        if (log != null)
        {
            log.Write(LogLevel.Warning, "Machines", $"Job {job.Id} · Configuration unconfirmed. Compare live and persisted settings before acknowledging.", reference);
            job.Error += $" Reference {reference}.";
        }
        job.Record(job.Error);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await Audit.Write(db, "system:configuration", "Lifecycle", job.Step, job.Id);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }
}
