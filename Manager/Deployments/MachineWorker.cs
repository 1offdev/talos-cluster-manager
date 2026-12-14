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
        return await new MachineConfig(machineTools, dispatcher, vault, scratch).Inspect(db, job, vmId, limit.Token);
    }

    internal async Task ChangeMachine(Job reviewed, MachineView view, string key, string value, string confirmation)
    {
        await using var db = await Authorized();
        if (confirmation != view.Name) throw new SafeError("Confirm the exact VM name.");
        if (reviewed.Status == "Config paused")
        {
            // Re-read the live resource. Acknowledging an uncertain outcome never issues another patch.
            var latest = await InspectMachine(reviewed, view.VmId, default);
            var state = await db.Jobs.SingleAsync(j => j.Id == reviewed.Id);
            RequireMachineState(state, reviewed);
            if (latest.Pending == null || latest.VmId != view.VmId || latest.Current.Digest != view.Current.Digest)
                throw new SafeError("Configuration changed again. Review the live version.");
            var changed = latest.Pending.Before != latest.Current.Digest;
            await MachineLedger.Finish(db, vault, state, latest,
                changed ? "Administrator acknowledged current configuration" : "No change observed after interruption", changed);
            return;
        }
        MachineSnapshot.Patch(key, value);
        await using var tx = await db.Database.BeginTransactionAsync();
        await IntegrationWorker.RequireIdle(db, reviewed.Id);
        var job = await db.Jobs.SingleAsync(j => j.Id == reviewed.Id);
        RequireMachineState(job, reviewed);
        if (!job.Nodes.Any(n => n.Id == view.VmId && n.Name == view.Name) ||
            view.Current.Labels.GetValueOrDefault(key) == value || view.Pending != null)
            throw new SafeError("Review the target and enter a different label value.");
        var edit = new MachineEdit(view.VmId, view.Current.Digest, key, value);
        var payload = vault.Seal("edit-" + job.Id, JsonSerializer.Serialize(edit));
        await db.Database.ExecuteSqlAsync($"INSERT INTO MachineEdits VALUES ({job.Id}, {payload})");
        job.Status = "Config queued";
        job.Step = $"Waiting to validate {view.Name} · {key}";
        job.Record(job.Step);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }
}

internal sealed class MachineWorker(IDbContextFactory<Store> factory, MachineConfig config, Vault vault,
    ILogger<MachineWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (await Next(stoppingToken)) continue;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogError("Machine configuration worker failed ({Type}).", ex.GetType().Name);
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
                await MachineLedger.Finish(db, vault, job, view, $"Verified {view.Pending!.Key} change", true);
                return true;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Reload after a possible uncertain commit. An already committed change stays complete.
                await db.Entry(job).ReloadAsync(ct);
                if (job.Status != "Configuring") return true;
            }
        }
        job.Status = "Config paused";
        job.Step = "Machine configuration needs review";
        job.Error = "Could not confirm the change. Inspect the VM and verify active and persistent settings before acknowledging. No automatic retry.";
        job.Record(job.Error);
        await db.SaveChangesAsync(ct);
        return true;
    }
}
