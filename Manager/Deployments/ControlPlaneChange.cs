using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Manager;

// Keep the original topology for review and confirmation until both changes
// converge. A two-voter transition is never a selectable or completed layout.
public record ControlPlaneChange(Node[] Targets, int Completed = 0, EtcdMember[]? Voters = null, Guid? Uuid = null)
{
    internal string Summary => $"{Completed}/2 verified · {string.Join(", ", Targets.Select(n => n.Name))}";

    private static Node[] Retiring(Job job) => job.Nodes.Where(n => n.Control).Skip(1).Reverse().ToArray();

    internal static string Confirmation(Job job, MaintenanceAction action) =>
        action == MaintenanceAction.ExpandControlPlane ? $"EXPAND {job.Name}" :
        $"DELETE {string.Join(' ', Retiring(job).Select(n => n.Name))}";

    internal static ControlPlaneChange Create(Job job, MaintenanceAction action)
    {
        var plan = job.Plan;
        var expanding = action == MaintenanceAction.ExpandControlPlane;
        if (plan.SeparateControls || plan.ControlCount != (expanding ? 1 : 3) ||
            action is not (MaintenanceAction.ExpandControlPlane or MaintenanceAction.ShrinkControlPlane))
            throw new SafeError("Only one ↔ three control planes without host separation rules are supported.");
        Topology.Validate(plan with { ControlCount = expanding ? 3 : 1 });
        if (!expanding) return new(Retiring(job));
        var first = job.Nodes.Single(n => n.Control).Name;
        if (job.Secrets == null || !first.EndsWith("-cp1", StringComparison.Ordinal))
            throw new SafeError("Expansion requires original cluster secrets and a managed first control plane.");
        return new([new(first[..^1] + "2", true), new(first[..^1] + "3", true)]);
    }

    internal static async Task CheckBackup(Store db, Vault vault, Job job, CancellationToken ct)
    {
        var settings = await ManagerBackups.Read(db, vault, ct);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var copy = await EtcdRecovery.Verified(db, settings)
            .Where(s => s.JobId == job.Id && s.Stamp >= now - 86400 && s.Stamp <= now)
            .OrderByDescending(s => s.Stamp).FirstOrDefaultAsync(ct);
        var captured = copy?.SourceJson == null ? [] : JsonSerializer.Deserialize<EtcdRecovery.Control[]>(copy.SourceJson);
        if (copy == null || !EtcdRecovery.Matches(settings, copy) || copy.ClusterName != job.Name || copy.Vip != job.Vip ||
            copy.TalosVersion != job.Plan.TalosVersion || copy.KubernetesVersion != job.Plan.KubernetesVersion ||
            captured == null || !EtcdRecovery.Controls(job).SequenceEqual(captured))
            throw new SafeError("Cancel unstarted maintenance and capture a verified etcd snapshot in Backups. It must match this control plane and be under 24 hours old.");
    }
}

public sealed partial class Dispatcher
{
    private async Task<Plan> ChangeControls(Store db, Job job, Connection connection, string dir, CancellationToken ct)
    {
        var plan = job.Plan;
        var intent = plan.Maintenance!;
        var change = intent.ControlPlane ?? throw new SafeError("Missing control-plane checkpoint.");
        var expanding = intent.Action == MaintenanceAction.ExpandControlPlane;
        var expected = ControlPlaneChange.Create(job, intent.Action);
        if (change.Completed is < 0 or > 2 || !change.Targets.Select(n => n.Name).SequenceEqual(expected.Targets.Select(n => n.Name)) ||
            change.Targets.Any(n => !n.Control) || !expanding && !change.Targets.Select(n => n.Id).SequenceEqual(expected.Targets.Select(n => n.Id)))
            throw new SafeError("Control-plane intent no longer matches the reviewed machines.");
        var api = talos as IControlPlane ?? throw new SafeError("Control-plane tools unavailable.");
        var machine = vm as IControlIdentity ?? throw new SafeError("VM identity verification unavailable.");
        var desired = plan with { ControlCount = expanding ? 3 : 1 };
        var location = desired.Target();
        var original = job.Nodes;
        Node[] Members(int done) => expanding
            ? [.. original.Where(n => n.Control), .. change.Targets.Take(done), .. original.Where(n => !n.Control)]
            : original.Where(n => !change.Targets.Take(done).Any(t => t.Id == n.Id)).ToArray();

        async Task Save(MaintenancePhase phase, string step)
        {
            ct.ThrowIfCancellationRequested();
            intent = intent with { Phase = phase, ControlPlane = change };
            job.Plan = plan with { Maintenance = intent };
            job.Step = step;
            job.Record(step);
            Audit.Step(db, job, "control plane", $"{intent.Action} · {phase} · {change.Completed}/2");
            await db.SaveChangesAsync(ct);
        }

        async Task<Node[]> Refresh(int count)
        {
            var snapshot = new Job { Name = job.Name, Vip = job.Vip, Plan = plan, Nodes = Members(count) };
            return await UpgradeNodes(snapshot, connection, ct);
        }

        async Task<EtcdMember[]> Quorum(Node[] live)
        {
            var report = await api.Voters(dir, live.Where(n => n.Control).ToArray(), ct);
            if (!report.Converged || report.Members.Length != live.Count(n => n.Control) ||
                live.Where(n => n.Control).Any(n => !report.Members.Any(m => m.Machine == n.Name)) ||
                report.Members.Any(m => change.Voters?.Any(old => old.Machine == m.Machine && old.Id != m.Id) == true))
                throw new SafeError("etcd voter identities changed. Verify membership and the elected leader.");
            return report.Members;
        }

        async Task<(Node[] Live, MaintenanceReport Report)> Verify(int count, string? draining = null)
        {
            var live = await Refresh(count);
            var report = await MaintenanceTool.Inspect(dir, plan, live, ct);
            if (report.Server != plan.KubernetesVersion || report.Nodes.Any(n => n.Kubelet != plan.KubernetesVersion ||
                n.Cordoned && n.Vm != draining))
                throw new SafeError("Resolve Kubernetes version drift and other cordoned nodes before changing control planes.");
            foreach (var control in live.Where(n => n.Control))
            {
                var selected = report.Nodes.Single(n => n.Vm == control.Name);
                if (await Upgrader.Version(dir, control, [control], ct) != plan.TalosVersion ||
                    await RollbackTool.Boot(dir, control, [control], ct) != selected.Boot)
                    throw new SafeError("Talos version or boot ID differs from the control-plane record.");
            }
            change = change with { Voters = await Quorum(live) };
            return (live, report);
        }

        if (intent.Phase == MaintenancePhase.Review)
        {
            await ControlPlaneChange.CheckBackup(db, vault, job, ct);
            var (live, _) = await Verify(0);
            await Upgrader.Healthy(dir, plan, live, ct);
            if (expanding)
            {
                await vm.Preflight(connection, location, change.Targets, ct);
                var staging = Directory.CreateDirectory(Path.Combine(dir, "controls")).FullName;
                await talos.Generate(staging, desired, vault.Open($"job-{job.Id}", job.Secrets!), ct);
                var yaml = await File.ReadAllTextAsync(Path.Combine(staging, "controlplane.yaml"), ct);
                Directory.Delete(staging, true);
                foreach (var target in change.Targets) StoreGenerated(job, target.Name + ".yaml", yaml);
            }
            else
            {
                foreach (var target in change.Targets)
                    if (!await vm.CheckDestroy(connection, location, target, ct))
                        throw new SafeError("Both retiring control planes must be verified in vCenter.");
            }
        }

        while (change.Completed < 2)
        {
            var index = change.Completed;
            var target = change.Targets[index];
            if (expanding)
            {
                if (intent.Phase is MaintenancePhase.Review or MaintenancePhase.CheckingControl)
                {
                    await Save(intent.Phase, ImageFactory.Step);
                    using var lease = (talos as TalosEngine)?.Artifacts?.UseImages();
                    var ova = await talos.Image(ct, plan.TalosVersion);
                    await vm.Preflight(connection, location, [target], ct);
                    await Verify(index);
                    await Save(MaintenancePhase.Importing, "Importing control plane · " + target.Name);
                    var id = await vm.Import(connection, location, target, ova, ct);
                    change.Targets[index] = target = target with { Id = id };
                    await Save(MaintenancePhase.Configuring, $"Imported {target.Name} · {id}");
                }
                if (intent.Phase == MaintenancePhase.Importing)
                {
                    var id = await vm.Find(connection, location, target, ct)
                        ?? throw new SafeError($"Cannot confirm import of {target.Name}. Verify the vCenter task.");
                    change.Targets[index] = target = target with { Id = id };
                    await Save(MaintenancePhase.Configuring, $"Recovered {target.Name} · {id}");
                }
                if (intent.Phase == MaintenancePhase.Configuring)
                {
                    if (Members(index).Any(n => n.Id == target.Id)) throw new SafeError("Control-plane VM identity conflict.");
                    var disk = await vm.Configure(connection, location, target, LoadGenerated(job)[target.Name + ".yaml"], ct);
                    change.Targets[index] = target = target with { DiskIdentity = disk };
                    await Save(MaintenancePhase.Joining, "Starting control plane and waiting for DHCP · " + target.Name);
                }
                if (intent.Phase == MaintenancePhase.Joining)
                {
                    await vm.PowerOn(connection, location, target, ct);
                    var ip = await vm.Address(connection, location, target, ct);
                    if (Members(index).Any(n => n.Ip == ip) || ip == plan.Vip || ip == plan.GatewayVip || ip == plan.F5Vip)
                        throw new SafeError("Control-plane address overlaps a recorded lease or VIP. Check DHCP.");
                    change.Targets[index] = target = target with { Ip = ip };
                    await Save(MaintenancePhase.Verifying, "Waiting for Talos and etcd to join · " + target.Name);
                    await talos.WaitForApi(dir, ip, ct);
                }
            }
            else
            {
                if (intent.Phase is MaintenancePhase.Review or MaintenancePhase.CheckingControl or MaintenancePhase.Draining)
                {
                    async Task<MaintenanceNode> Victim()
                    {
                        var (live, report) = await Verify(index, target.Name);
                        target = live.Single(n => n.Id == target.Id);
                        var current = report.Nodes.Single(n => n.Vm == target.Name);
                        var uuid = await machine.ControlUuid(connection, plan, target, true, ct);
                        if (intent.Identity != null && (intent.Identity != current.Identity || intent.Boot != current.Boot || change.Uuid != uuid))
                            throw new SafeError("Control-plane identity changed during drain. Verify UID, boot and VM.");
                        await api.CheckRemoval(dir, plan, current, uuid, ct);
                        if (!await vm.CheckDestroy(connection, location, target, ct))
                            throw new SafeError("The selected VM could not be verified in vCenter.");
                        change = change with { Uuid = uuid };
                        change.Targets[index] = target;
                        intent = intent with { Identity = current.Identity, Boot = current.Boot };
                        return current;
                    }
                    var victim = await Victim();
                    if (!victim.Cordoned || !await MaintenanceTool.Drained(dir, plan, victim.Identity, ct))
                    {
                        await Save(MaintenancePhase.Draining, "Draining control plane · " + target.Name);
                        await RollbackTool.Drain(dir, plan, victim.Identity, ct);
                    }
                    victim = await Victim();
                    if (!victim.Cordoned || !await MaintenanceTool.Drained(dir, plan, victim.Identity, ct))
                        throw new SafeError("Verify workload eviction and cordon before control-plane retirement.");
                    await Save(MaintenancePhase.ResettingControl, "Leaving etcd and resetting the system disk · " + target.Name);
                    await api.ResetControl(dir, target, ct);
                }
                if (intent.Phase == MaintenancePhase.ResettingControl)
                {
                    if (await machine.ControlUuid(connection, plan, target, false, ct) != change.Uuid)
                        throw new SafeError("Cannot confirm shutdown of the original VM.");
                    await Quorum(await Refresh(index + 1));
                    await Save(MaintenancePhase.DeletingVm, $"Deleting retired control plane · {target.Name} · {target.Id}");
                    await vm.Destroy(connection, location, target, ct);
                }
                if (intent.Phase == MaintenancePhase.DeletingVm)
                {
                    if (await vm.CheckDestroy(connection, location, target, ct))
                        throw new SafeError("The retired VM remains. Inspect Recent Tasks before continuing.");
                    if (await MaintenanceTool.NodeExists(dir, plan, intent.Identity!, ct))
                    {
                        await Save(MaintenancePhase.DeletingNode, "Removing Kubernetes node · " + target.Name);
                        await MaintenanceTool.DeleteNode(dir, plan, intent.Identity!, ct);
                    }
                    else await Save(MaintenancePhase.Verifying, "Retired VM and Kubernetes node absent");
                }
                if (intent.Phase == MaintenancePhase.DeletingNode)
                {
                    if (await MaintenanceTool.NodeExists(dir, plan, intent.Identity!, ct))
                        throw new SafeError("The old Kubernetes node remains. Verify its UID and deletion status.");
                    await Save(MaintenancePhase.Verifying, "Verifying remaining voters");
                }
            }

            if (intent.Phase != MaintenancePhase.Verifying) throw new SafeError("Unknown control-plane checkpoint.");
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    var (live, _) = await Verify(index + 1);
                    if (expanding) change.Targets[index] = live.Single(n => n.Id == target.Id);
                    break;
                }
                catch (SafeError) when (attempt < 24) { await Task.Delay(TimeSpan.FromSeconds(10), ct); }
            }
            intent = intent with { Identity = null, Boot = null };
            change = change with { Completed = index + 1, Uuid = null };
            await Save(change.Completed == 2 ? MaintenancePhase.Verifying : MaintenancePhase.CheckingControl,
                $"Verified {target.Name} {(expanding ? "joined" : "retired")} · {change.Completed}/2");
        }

        var (final, _) = await Verify(2);
        await Upgrader.Healthy(dir, desired, final, ct);
        await api.SetEndpoints(dir, final.Where(n => n.Control).ToArray(), ct);
        var config = await File.ReadAllTextAsync(Path.Combine(dir, "talosconfig"), ct);
        if (string.IsNullOrWhiteSpace(config)) throw new SafeError("Missing updated Talos configuration.");
        StoreGenerated(job, "talosconfig", config);
        if (!expanding)
            foreach (var retired in change.Targets) StoreGenerated(job, retired.Name + ".yaml", null);
        job.Talosconfig = vault.Seal("talosconfig-" + job.Id, config);
        job.Nodes = final;
        job.Step = $"Verified {desired.ControlCount} control-plane {(expanding ? "voters" : "voter")} · download the updated talosconfig";
        return desired;
    }
}
