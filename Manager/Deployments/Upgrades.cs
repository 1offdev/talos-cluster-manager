using Microsoft.EntityFrameworkCore;

namespace Manager;

public record UpgradeIntent(string Target, int Verified = 0, string? Pending = null,
    Guid? Before = null, TalosBoot[]? Boots = null, RollbackIntent? Rollback = null)
{
    // Add a path only after both releases, VMware installer and CLI have been checked.
    public static string? Next(string current) => current switch
    {
        "v1.14.6" => "v1.14.7",
        "v1.14.7" => "v1.14.8",
        _ => null
    };

    internal static void Validate(Job job)
    {
        var plan = job.Plan;
        var nodes = job.Nodes;
        if (plan.Imported || !job.BootstrapConfirmed || job.Kubeconfig == null || job.Talosconfig == null ||
            nodes.Length is < 1 or > 25 || plan.ControlCount is not (1 or 3) ||
            nodes.Length != plan.ControlCount + plan.TotalWorkers || nodes.Count(n => n.Control) != plan.ControlCount ||
            nodes.Select(n => n.Name).Distinct().Count() != nodes.Length ||
            nodes.Any(n => n.Removed || n.Removing || n.Id == null || n.DiskIdentity == null) ||
            nodes.Select(n => n.Id).Distinct().Count() != nodes.Length)
            throw new SafeError("Upgrade requires a managed cluster with all recorded VMs, verified disks and both configuration files.");
        Release.Validate(plan);
    }
}

public partial class ConsoleService
{
    public async Task<VersionReview> InspectVersions(int id, CancellationToken ct)
    {
        await using var db = await Authorized(id, ClusterAction.Upgrade | ClusterAction.Rollback);
        var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == id, ct);
        if (job.Status is not ("Complete" or "Upgrade paused" or "Rollback paused")) throw new SafeError("Wait for the current operation to finish.");
        UpgradeIntent.Validate(job);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        var dir = Directory.CreateDirectory(Path.Combine(scratch.Root, "talos-job-versions-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "talosconfig"), vault.Open("talosconfig-" + id, job.Talosconfig!), limit.Token);
            var c = vault.Read(await db.Admins.SingleAsync(ct), job.Plan.VCenter);
            var nodes = await dispatcher.UpgradeNodes(job, c, limit.Token);
            var versions = await dispatcher.InspectVersions(dir, job, nodes, limit.Token);
            await using var check = await Authorized(id, ClusterAction.Upgrade | ClusterAction.Rollback);
            return versions;
        }
        finally { Directory.Delete(dir, true); }
    }

    public async Task DiscardUpgrade(Job reviewed)
    {
        await using var db = await factory.CreateDbContextAsync();
        await using var tx = await db.Database.BeginTransactionAsync();
        await RequireAccess(db, reviewed.Id, ClusterAction.Upgrade);
        var job = await db.Jobs.SingleAsync(j => j.Id == reviewed.Id);
        if (job.Status != "Upgrade paused" || job.Updated != reviewed.Updated ||
            job.Plan.Upgrade is not { Verified: 0, Pending: null, Rollback: null })
            throw new SafeError("An upgrade command may have started. Review the latest activity.");
        job.Plan = job.Plan with { Upgrade = null };
        job.Status = "Complete";
        job.Error = null;
        job.Step = "Upgrade cancelled before any node changes";
        job.Record(job.Step);
        await Approve(db, job, "Cancel unstarted Talos upgrade");
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    public async Task QueueUpgrade(Job reviewed, string target, string confirmation, bool backup, MaintenanceWindow? window = null)
    {
        await using var db = await factory.CreateDbContextAsync();
        await using var tx = await db.Database.BeginTransactionAsync();
        await RequireAccess(db, reviewed.Id, ClusterAction.Upgrade);
        await IntegrationWorker.RequireIdle(db, reviewed.Id);
        var job = await db.Jobs.SingleAsync(j => j.Id == reviewed.Id);
        PrepareUpgrade(job, reviewed, target, confirmation, backup, (await Principal()).Identity?.Name ?? "operator");
        await Schedule(job, window);
        await Approve(db, job, $"Upgrade Talos to {target}");
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    internal static void PrepareUpgrade(Job job, Job reviewed, string target, string confirmation, bool backup, string actor = "operator")
    {
        if (job.Status is not ("Complete" or "Upgrade paused") || job.Status != reviewed.Status ||
            job.Intent != reviewed.Intent || job.Resources != reviewed.Resources || job.Updated != reviewed.Updated)
            throw new SafeError("Cluster state changed. Refresh and review before upgrading.");
        UpgradeIntent.Validate(job);
        var plan = job.Plan;
        if (plan.Upgrade?.Rollback != null || target != UpgradeIntent.Next(plan.TalosVersion) || (job.Status == "Upgrade paused" && plan.Upgrade?.Target != target))
            throw new SafeError("Select a supported forward Talos patch.");
        if (!backup || job.Name != confirmation)
            throw new SafeError("Confirm backups and type the exact cluster name.");
        job.Plan = plan with { Upgrade = plan.Upgrade ?? new(target) };
        job.Status = "Upgrade queued";
        job.Step = "Waiting for upgrade checks";
        job.Error = null;
        job.Record($"{actor} confirmed backups and rolling Talos upgrade to {target}");
    }
}

public sealed partial class Dispatcher
{
    internal async Task<Node[]> UpgradeNodes(Job job, Connection c, CancellationToken ct)
    {
        if (vm is not INodeInventory source) throw new SafeError("vCenter VM verification is unavailable.");
        var original = job.Nodes;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var nodes = await source.ReadNodes(c, job.Plan, original, timeout.Token);
        if (nodes.Length != original.Length || nodes.Select(n => n.Ip).Distinct().Count() != nodes.Length ||
            nodes.Select(n => n.Mac).Distinct().Count() != nodes.Length)
            throw new SafeError("Verify unique DHCP leases and network adapters on all VMs.");
        for (int i = 0; i < nodes.Length; i++)
        {
            var n = nodes[i];
            var old = original[i];
            if (n.Id != old.Id || n.Name != old.Name || n.Control != old.Control || n.DiskIdentity != old.DiskIdentity ||
                n.Mac == null || old.Mac != null && old.Mac != n.Mac || n.Ip == null || n.Ip == job.Vip ||
                n.Ip == job.Plan.GatewayVip || n.Ip == job.Plan.F5Vip)
                throw new SafeError($"Cannot verify {old.Name}. Check VM identity, NIC, power and DHCP in vCenter.");
            VipPool.Validate(n.Ip);
            if (old.Ip != n.Ip)
            {
                job.Record($"vCenter · {n.Name} · IP {old.Ip} → {n.Ip}");
                nodes[i] = n with { PreviousIp = old.Ip };
            }
        }
        job.Nodes = nodes;
        return nodes;
    }

    private ITalosUpgrade Upgrader => talos as ITalosUpgrade ?? throw new SafeError("Talos upgrade tools are unavailable.");

    internal async Task<Dictionary<string, string>> Versions(string dir, Node[] nodes, CancellationToken ct)
    {
        var versions = new Dictionary<string, string>();
        foreach (var node in nodes)
            versions.Add(node.Name, await Upgrader.Version(dir, node, nodes, ct));
        return versions;
    }

    private static string UpgradeRecovery(Job job) => job.Plan.Upgrade?.Rollback != null
        ? " Check the VM console, Talos boot, drain events and cordons. A submitted rollback is never repeated. Resume only after verifying the recorded target."
        : job.Plan.Upgrade?.Pending is string name
        ? $" Inspect {name} for a staged upgrade, drain or reboot. Verify the target version and node health before resuming. The manager will never repeat that command."
        : " Check VM identity, Talos access, etcd and Kubernetes readiness before resuming.";

    private async Task Rollout(Store db, Job job, CancellationToken ct)
    {
        if (job.Plan.Upgrade?.Rollback != null)
        {
            await RollBackCluster(db, job, ct);
            return;
        }
        if (job.Status != "Upgrade queued")
            throw new SafeError(job.Status == "Stopping upgrade" ? "Operator stopped the upgrade." : "Worker restarted during upgrade.");
        UpgradeIntent.Validate(job);
        var plan = job.Plan;
        var state = plan.Upgrade ?? throw new SafeError("Missing upgrade intent.");
        if (state.Target != UpgradeIntent.Next(plan.TalosVersion)) throw new SafeError("Unsupported upgrade path.");
        job.Status = "Upgrading";
        async Task Save(string step)
        {
            job.Plan = plan with { Upgrade = state };
            job.Step = step;
            job.Record(step);
            Audit.Step(db, job, "upgrade", step);
            await db.SaveChangesAsync(ct);
        }
        await Save("Checking VM identities, versions and cluster health");
        var connection = vault.Read(await db.Admins.SingleAsync(ct), job.Plan.VCenter);
        var dir = Directory.CreateDirectory(Path.Combine(scratch.Root, "talos-job-upgrade-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "talosconfig"), vault.Open("talosconfig-" + job.Id, job.Talosconfig!), ct);
            await File.WriteAllTextAsync(Path.Combine(dir, "kubeconfig"), vault.Open("kubeconfig-" + job.Id, job.Kubeconfig!), ct);
            while (true)
            {
                var nodes = await UpgradeNodes(job, connection, ct);
                var ordered = nodes.OrderByDescending(n => n.Control).ToArray();
                var versions = await Versions(dir, nodes, ct);
                for (int i = 0; i < ordered.Length; i++)
                {
                    var name = ordered[i].Name;
                    var expected = i < state.Verified || name == state.Pending ? state.Target : plan.TalosVersion;
                    if (versions[name] != expected)
                        throw new SafeError($"Unexpected Talos version on {name}. Expected {expected}. Check the running OS and recent maintenance.");
                }
                if (state.Pending != null && state.Before is Guid before)
                {
                    var changed = ordered.Single(n => n.Name == state.Pending);
                    var boot = await RollbackTool.Boot(dir, changed, nodes, ct);
                    if (boot == before) throw new SafeError("The new Talos boot has not been verified.");
                    if ((state.Boots?.Length ?? 0) == state.Verified)
                    {
                        state = state with { Boots = [.. state.Boots ?? [], new(changed.Name, changed.Id!, changed.DiskIdentity!, before, boot)] };
                        await Save($"Observed {changed.Name} running {state.Target} after reboot");
                    }
                }
                await Upgrader.Healthy(dir, plan, nodes, ct);
                if (state.Pending != null)
                {
                    var previous = ordered[state.Verified];
                    if (previous.Name != state.Pending) throw new SafeError("Upgrade node order changed.");
                    state = state with { Pending = null, Before = null, Verified = state.Verified + 1 };
                    await Save($"Verified {previous.Name} · {state.Target} · cluster healthy");
                }
                if (state.Verified == ordered.Length) break;

                var next = ordered[state.Verified];
                // The status concurrency check prevents a stop from racing the next intent.
                state = state with { Pending = next.Name, Before = await RollbackTool.Boot(dir, next, nodes, ct) };
                await Save($"Draining and upgrading {next.Name} · {state.Verified + 1} of {ordered.Length}");
                ct.ThrowIfCancellationRequested();
                await Upgrader.Upgrade(dir, next, state.Target, nodes, ct);
                await Save($"Checking {next.Name} after reboot and verifying cluster health");
            }
        }
        finally { Directory.Delete(dir, true); }
        job.Plan = plan with
        {
            TalosVersion = state.Target,
            Upgrade = null,
            TalosHistory = [.. plan.TalosHistory ?? [], new(DateTime.UtcNow, plan.TalosVersion, state.Target, false, state.Boots ?? [])]
        };
        job.Status = "Complete";
        job.Step = $"Talos {state.Target} verified on all {(job.Nodes.Length == 5 ? "five" : job.Nodes.Length.ToString())} nodes";
        job.Record(job.Step);
        await db.SaveChangesAsync(ct);
    }
}
