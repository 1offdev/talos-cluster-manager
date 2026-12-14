using Microsoft.EntityFrameworkCore;

namespace Manager;

public record TalosBoot(string Name, string VmId, string Disk, Guid Before, Guid After);
public record TalosChange(DateTime At, string From, string To, bool Rollback, TalosBoot[] Nodes);
public record VersionReview(Dictionary<string, string> Versions, string? Blocked);
public record RollbackIntent(TalosChange Source, UpgradeIntent? Interrupted, KubernetesIdentity? Drained = null)
{
    internal static RollbackIntent? Candidate(Job job)
    {
        var plan = job.Plan;
        if (plan.Upgrade?.Rollback != null) return plan.Upgrade.Rollback;
        var change = plan.TalosHistory?.LastOrDefault();
        if (plan.Upgrade is { } active)
        {
            if (active.Boots == null || active.Boots.Length != active.Verified + (active.Pending == null ? 0 : 1) ||
                active.Pending != null && active.Boots.LastOrDefault()?.Name != active.Pending)
                return null;
            change = new(job.Updated, plan.TalosVersion, active.Target, false, active.Boots);
        }
        else if (change?.To != plan.TalosVersion || change.Nodes.Length != job.Nodes.Length) return null;

        if (change.Rollback || change.Nodes.Length == 0 || UpgradeIntent.Next(change.From) != change.To ||
            change.Nodes.Select(n => n.Name).Distinct().Count() != change.Nodes.Length) return null;
        return new(change, plan.Upgrade);
    }

    internal TalosBoot[] Order => Source.Nodes.Reverse().ToArray();

    internal void Verify(Node[] nodes, Dictionary<string, string> versions, int verified, string? pending)
    {
        var order = Order;
        if (verified < 0 || verified > order.Length || pending != null && order.ElementAtOrDefault(verified)?.Name != pending)
            throw new SafeError("Rollback order changed. Check deployment history.");
        foreach (var boot in order)
            if (boot.Before == Guid.Empty || boot.After == Guid.Empty || boot.Before == boot.After ||
                !nodes.Any(n => n.Name == boot.Name && n.Id == boot.VmId && n.DiskIdentity == boot.Disk))
                throw new SafeError("The original VM and system disk must match the recorded upgrade.");
        foreach (var node in nodes)
        {
            var source = order.Skip(verified).Any(b => b.Name == node.Name && node.Name != pending);
            if (versions[node.Name] != (source ? Source.To : Source.From))
                throw new SafeError($"Unexpected version on {node.Name}. Inspect the last reboot and any pending Talos operations.");
        }
    }
}

public partial class ConsoleService
{
    public async Task QueueRollback(Job reviewed, string confirmation, bool backup, bool risk)
    {
        await using var db = await factory.CreateDbContextAsync();
        await using var tx = await db.Database.BeginTransactionAsync();
        await RequireAccess(db, reviewed.Id, ClusterAction.Rollback);
        await IntegrationWorker.RequireIdle(db, reviewed.Id);
        var job = await db.Jobs.SingleAsync(j => j.Id == reviewed.Id);
        PrepareRollback(job, reviewed, confirmation, backup, risk, (await Principal()).Identity?.Name ?? "operator");
        await Approve(db, job, $"Roll back Talos to {job.Plan.Upgrade!.Rollback!.Source.From}");
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    internal static void PrepareRollback(Job job, Job reviewed, string confirmation, bool backup, bool risk, string actor = "operator")
    {
        if (job.Status is not ("Complete" or "Upgrade paused" or "Rollback paused") || job.Status != reviewed.Status ||
            job.Intent != reviewed.Intent || job.Resources != reviewed.Resources || job.Updated != reviewed.Updated)
            throw new SafeError("Refresh the cluster and review the current version history.");
        UpgradeIntent.Validate(job);
        if (!risk || !backup || confirmation != job.Name)
            throw new SafeError("Acknowledge rollback risks, verify backups and type the exact cluster name.");
        var request = RollbackIntent.Candidate(job) ?? throw new SafeError("No verified previous Talos upgrade is available.");
        var plan = job.Plan;
        job.Plan = plan with
        {
            Upgrade = job.Status == "Rollback paused" ? plan.Upgrade : new(request.Source.From, Rollback: request)
        };
        job.Status = "Rollback queued";
        job.Error = null;
        job.Step = "Waiting for rollback checks";
        job.Record($"{actor} confirmed backups and rollback risk · {request.Source.To} → {request.Source.From}");
    }

    public async Task DiscardRollback(Job reviewed)
    {
        await using var db = await factory.CreateDbContextAsync();
        await using var tx = await db.Database.BeginTransactionAsync();
        await RequireAccess(db, reviewed.Id, ClusterAction.Rollback);
        var job = await db.Jobs.SingleAsync(j => j.Id == reviewed.Id);
        if (job.Status != "Rollback paused" || job.Updated != reviewed.Updated ||
            job.Plan.Upgrade is not { Verified: 0, Pending: null, Rollback: { Drained: null } request })
            throw new SafeError("A rollback command may have started. Review the latest activity.");
        job.Plan = job.Plan with { Upgrade = request.Interrupted };
        job.Status = request.Interrupted == null ? "Complete" : "Upgrade paused";
        job.Error = null;
        job.Step = "Rollback cancelled before any node changes";
        job.Record(job.Step);
        await Approve(db, job, "Cancel unstarted rollback");
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }
}

public sealed partial class Dispatcher
{
    private ITalosRollback RollbackTool => talos as ITalosRollback ?? throw new SafeError("Talos rollback tools unavailable.");

    internal async Task<VersionReview> InspectVersions(string dir, Job job, Node[] nodes, CancellationToken ct)
    {
        var versions = await Versions(dir, nodes, ct);
        var candidate = RollbackIntent.Candidate(job);
        if (candidate == null) return new(versions, "No previous managed installation has verified boot history.");
        var state = job.Plan.Upgrade?.Rollback != null ? job.Plan.Upgrade : null;
        try
        {
            await CheckHistory(dir, candidate, state, nodes, versions, ct);
            return new(versions, null);
        }
        catch (SafeError e) { return new(versions, e.Message); }
    }

    private async Task CheckHistory(string dir, RollbackIntent request, UpgradeIntent? state, Node[] nodes,
        Dictionary<string, string> versions, CancellationToken ct)
    {
        var verified = state?.Verified ?? 0;
        request.Verify(nodes, versions, verified, state?.Pending);
        foreach (var entry in request.Order.Skip(verified))
        {
            var node = nodes.Single(n => n.Name == entry.Name);
            var boot = await RollbackTool.Boot(dir, node, nodes, ct);
            if (entry.Name == state?.Pending ? boot == entry.After : boot != entry.After)
                throw new SafeError($"The boot ID of {entry.Name} does not match the rollout checkpoint. Verify recent maintenance.");
        }
    }

    private async Task RollBackCluster(Store db, Job job, CancellationToken ct)
    {
        if (job.Status != "Rollback queued")
            throw new SafeError(job.Status == "Stopping rollback" ? "Operator stopped rollback." : "Worker restarted during rollback.");
        UpgradeIntent.Validate(job);
        var plan = job.Plan;
        var state = plan.Upgrade!;
        var request = state.Rollback!;
        var source = request.Source;
        if (source.Rollback || UpgradeIntent.Next(source.From) != source.To || state.Target != source.From || source.Nodes.Length == 0)
            throw new SafeError("Unsupported rollback path.");
        job.Status = "Rolling back";
        async Task Save(string step)
        {
            state = state with { Rollback = request };
            job.Plan = plan with { Upgrade = state };
            job.Step = step;
            job.Record(step);
            Audit.Step(db, job, "rollback", step);
            await db.SaveChangesAsync(ct);
        }

        await Save("Checking rollback history, current boot IDs and health");
        var c = vault.Read(await db.Admins.SingleAsync(ct), job.Plan.VCenter);
        var dir = Directory.CreateDirectory(Path.Combine(scratch.Root, "talos-job-rollback-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "talosconfig"), vault.Open("talosconfig-" + job.Id, job.Talosconfig!), ct);
            await File.WriteAllTextAsync(Path.Combine(dir, "kubeconfig"), vault.Open("kubeconfig-" + job.Id, job.Kubeconfig!), ct);
            if (state.Verified == source.Nodes.Length)
            {
                // Last verification was persisted, but the final status commit was interrupted.
                var current = await UpgradeNodes(job, c, ct);
                request.Verify(current, await Versions(dir, current, ct), state.Verified, null);
                await Upgrader.Healthy(dir, plan, current, ct);
            }
            while (state.Verified < source.Nodes.Length)
            {
                var nodes = await UpgradeNodes(job, c, ct);
                var versions = await Versions(dir, nodes, ct);
                await CheckHistory(dir, request, state, nodes, versions, ct);
                var entry = request.Order[state.Verified];
                var node = nodes.Single(n => n.Name == entry.Name);
                if (state.Pending == null)
                {
                    var recovery = request.Interrupted?.Pending == entry.Name && state.Verified == 0;
                    if (!recovery) await Upgrader.Healthy(dir, plan, nodes, ct);
                    var identity = await RollbackTool.CheckDrain(dir, plan, node, nodes, entry.After, recovery, ct);
                    request = request with { Drained = identity };
                    await Save($"Draining {node.Name} for rollback · {state.Verified + 1} of {source.Nodes.Length}");
                    ct.ThrowIfCancellationRequested();
                    await RollbackTool.Drain(dir, plan, identity, ct);
                    if (await RollbackTool.Boot(dir, node, nodes, ct) != entry.After ||
                        await Upgrader.Version(dir, node, nodes, ct) != source.To)
                        throw new SafeError("Node rebooted during drain. Review the VM and restore scheduling manually.");
                    state = state with { Pending = node.Name };
                    await Save($"Requesting Talos rollback on {node.Name}");
                    ct.ThrowIfCancellationRequested();
                    await RollbackTool.Rollback(dir, node, nodes, ct);
                    await Save($"Waiting for {node.Name} to reboot into {source.From}");
                    nodes = await WaitForRollback(dir, job, c, entry, source.From, ct);
                    node = nodes.Single(n => n.Name == entry.Name);
                }

                var boot = await RollbackTool.Boot(dir, node, nodes, ct);
                if (boot == entry.After || await Upgrader.Version(dir, node, nodes, ct) != source.From)
                    throw new SafeError("Rollback has not been confirmed by the rebooted node.");
                await RollbackTool.RestoreScheduling(dir, plan, node, request.Drained!, boot, ct);
                await Upgrader.Healthy(dir, plan, nodes, ct);
                request.Verify(nodes, await Versions(dir, nodes, ct), state.Verified, node.Name);
                request = request with { Drained = null };
                state = state with
                {
                    Pending = null,
                    Verified = state.Verified + 1,
                    Boots = [.. state.Boots ?? [], entry with { Before = entry.After, After = boot }]
                };
                await Save($"Verified {node.Name} · {source.From} · scheduling restored and cluster healthy");
            }
        }
        finally { Directory.Delete(dir, true); }

        var history = (plan.TalosHistory ?? []).ToList();
        if (request.Interrupted != null) history.Add(source);
        history.Add(new(DateTime.UtcNow, source.To, source.From, true, state.Boots!));
        job.Plan = plan with { TalosHistory = history.ToArray(), TalosVersion = source.From, Upgrade = null };
        job.Status = "Complete";
        job.Step = $"Rolled back to Talos {source.From} · cluster healthy";
        job.Record(job.Step);
        await db.SaveChangesAsync(ct);
    }

    private async Task<Node[]> WaitForRollback(string dir, Job job, Connection c, TalosBoot entry, string expected, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(15));
        try
        {
            while (true)
            {
                try
                {
                    var nodes = await UpgradeNodes(job, c, timeout.Token);
                    var node = nodes.Single(n => n.Name == entry.Name);
                    if (await Upgrader.Version(dir, node, nodes, timeout.Token) == expected &&
                        await RollbackTool.Boot(dir, node, nodes, timeout.Token) != entry.After) return nodes;
                }
                catch (SafeError) { /* Only read probes are retried while VMware Tools and Talos return. */ }
                await Task.Delay(TimeSpan.FromSeconds(10), timeout.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new SafeError("Timed out waiting for the previous Talos version and a new boot ID.");
        }
    }
}
