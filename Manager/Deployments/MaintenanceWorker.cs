using Microsoft.EntityFrameworkCore;

namespace Manager;

public sealed partial class Dispatcher
{
    private IMaintenance MaintenanceTool => talos as IMaintenance ?? throw new SafeError("Maintenance tools unavailable.");

    internal async Task StopMaintenance(Store db, Job job, string actor = "system:dispatcher", Func<Task>? authorize = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        if (authorize != null) await authorize();
        var count = await db.Jobs.Where(j => j.Id == job.Id && j.Intent == job.Intent &&
            (j.Status == "Maintenance queued" || j.Status == "Maintaining"))
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, "Stopping maintenance").SetProperty(j => j.Updated, DateTime.UtcNow));
        if (count != 1) throw new SafeError("The operation changed. Check its latest status.");
        await Audit.Write(db, actor, "Approval", "Stop maintenance", job.Id);
        await tx.CommitAsync();
        lock (gate) if (active is { } run && run.Id == job.Id) run.Source.Cancel();
    }

    private static string MaintenanceRecovery(Job job) => job.Plan.Maintenance switch
    {
        { Phase: MaintenancePhase.Review, Worker.Completed: > 0 } => " Verified additions remain. Resume or cancel the remaining workers.",
        { Phase: MaintenancePhase.Review } => " No change was submitted. Review preflight or cancel.",
        { Phase: MaintenancePhase.Rebooting } => " Inspect the console and boot ID. Resume checks the reboot and will never repeat it.",
        { Phase: MaintenancePhase.Importing } => " Inspect the import in vCenter. Resume can only adopt the verified VM.",
        { Phase: MaintenancePhase.DeletingVm or MaintenancePhase.DeletingNode } => " Verify deletion in vCenter and Kubernetes. Resume checks the pending deletion without repeating it.",
        { Phase: MaintenancePhase.ResettingControl } => " Verify the VM is powered off and etcd lists only surviving members. Resume never repeats reset.",
        { ControlPlane: not null } => " Check vCenter tasks, Kubernetes and etcd. With two voting members both must stay online. Resume from the recorded checkpoint.",
        { Worker: not null } => " Inspect both VM and Kubernetes inventory before resuming. No resources will be automatically cleaned up.",
        { Action: MaintenanceAction.UpgradeKubernetes } => " Inspect control-plane pods, proxy and kubelets. Wait for ongoing changes to settle before confirming recovery.",
        _ => " Verify scheduling, workloads and any drain in progress before confirming recovery."
    };

    private async Task WriteConfigs(Job job, string dir, CancellationToken ct)
    {
        await File.WriteAllTextAsync(Path.Combine(dir, "talosconfig"), vault.Open("talosconfig-" + job.Id, job.Talosconfig!), ct);
        await File.WriteAllTextAsync(Path.Combine(dir, "kubeconfig"), vault.Open("kubeconfig-" + job.Id, job.Kubeconfig!), ct);
    }

    internal async Task<MaintenanceReport> ReviewMaintenance(Store db, Job job, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        var dir = Directory.CreateDirectory(Path.Combine(scratch.Root, "talos-job-review-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            await WriteConfigs(job, dir, timeout.Token);
            var connection = vault.Read(await db.Admins.SingleAsync(timeout.Token), job.Plan.VCenter);
            var nodes = await UpgradeNodes(job, connection, timeout.Token);
            return await MaintenanceTool.Inspect(dir, job.Plan, nodes, timeout.Token);
        }
        finally { Directory.Delete(dir, true); }
    }

    private async Task Maintain(Store db, Job job, CancellationToken ct)
    {
        if (job.Status != "Maintenance queued")
            throw new SafeError(job.Status == "Stopping maintenance" ? "Maintenance stopped." : "The worker restarted during maintenance.");
        UpgradeIntent.Validate(job);
        var plan = job.Plan;
        var intent = plan.Maintenance ?? throw new SafeError("Missing maintenance intent.");
        if (plan.Upgrade != null) throw new SafeError("Resolve the active Talos upgrade before maintenance.");
        job.Status = "Maintaining";
        async Task Save(MaintenancePhase phase, string step)
        {
            ct.ThrowIfCancellationRequested();
            intent = intent with { Phase = phase };
            job.Plan = plan with { Maintenance = intent };
            job.Step = step;
            job.Record(step);
            Audit.Step(db, job, "maintenance", $"{intent.Action} · {phase}");
            await db.SaveChangesAsync(ct);
        }

        await Save(intent.Phase, "Verifying vCenter, Talos, etcd and Kubernetes · " + intent.Description);
        var connection = vault.Read(await db.Admins.SingleAsync(ct), job.Plan.VCenter);
        var dir = Directory.CreateDirectory(Path.Combine(scratch.Root, "talos-job-maintenance-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            if (intent.Action != MaintenanceAction.RotateClients)
                await WriteConfigs(job, dir, ct);
            if (intent.Action == MaintenanceAction.RotateClients)
            {
                await Save(MaintenancePhase.Review, "Issuing and verifying new client credentials");
                var nodes = await UpgradeNodes(job, connection, ct);
                await RotateClients(job, dir, nodes, ct);
                job.Step = "Client credentials rotated · download both new configuration files";
            }
            else if (intent.Action is MaintenanceAction.ExpandControlPlane or MaintenanceAction.ShrinkControlPlane)
            {
                plan = await ChangeControls(db, job, connection, dir, ct);
            }
            else if (intent.Worker != null)
            {
                plan = await ChangeWorkers(db, job, connection, dir, ct);
            }
            else if (intent.Action == MaintenanceAction.UpgradeKubernetes)
            {
                var target = intent.Target ?? throw new SafeError("Missing Kubernetes target.");
                if (MaintenanceIntent.NextKubernetes(plan.KubernetesVersion) != target)
                    throw new SafeError("Unsupported Kubernetes upgrade path.");
                var nodes = await UpgradeNodes(job, connection, ct);
                var versions = await Versions(dir, nodes, ct);
                if (versions.Values.Any(version => version != plan.TalosVersion))
                    throw new SafeError("Resolve Talos version drift before upgrading Kubernetes.");
                await Upgrader.Healthy(dir, plan, nodes, ct);
                if (intent.Phase != MaintenancePhase.Verifying)
                {
                    var report = await MaintenanceTool.Inspect(dir, plan, nodes, ct);
                    // A resumed Talos-native Kubernetes upgrade can contain a mix
                    // of source and target components. Never permit other releases.
                    string[] allowed = intent.Phase == MaintenancePhase.Applying
                        ? [plan.KubernetesVersion, target] : [plan.KubernetesVersion];
                    await MaintenanceTool.VerifyComponents(dir, plan, nodes, report, allowed, ct);
                    intent = intent with { Progress = null };
                    await Save(intent.Phase, $"Checking upgrade plan · Kubernetes {plan.KubernetesVersion} → {target}");
                    await MaintenanceTool.UpgradeKubernetes(dir, plan, nodes, target, true, ct);
                    var transition = $"Kubernetes {plan.KubernetesVersion} → {target}";
                    await Save(MaintenancePhase.Applying, $"{transition} · Waiting for upgrade details");
                    await MaintenanceTool.UpgradeKubernetes(dir, plan, nodes, target, false, ct, async update =>
                    {
                        ct.ThrowIfCancellationRequested();
                        intent = intent with { Progress = update };
                        job.Plan = plan with { Maintenance = intent };
                        job.Step = $"{transition} · {update.Summary}";
                        if (update.Detail == "Updated" || update.Vm == null) job.Record(job.Step);
                        else job.Updated = DateTime.UtcNow;
                        await db.SaveChangesAsync(ct);
                    });
                    intent = intent with
                    {
                        Progress = new("Verification", "Checking cluster health and versions", null,
                        0, 0, KubernetesRollout.Steps)
                    };
                    await Save(MaintenancePhase.Verifying, $"{transition} · Checking control planes, proxy and kubelets");
                }
                nodes = await UpgradeNodes(job, connection, ct);
                await Upgrader.Healthy(dir, plan, nodes, ct);
                var final = await MaintenanceTool.Inspect(dir, plan, nodes, ct);
                await MaintenanceTool.VerifyComponents(dir, plan, nodes, final, [target], ct);
                plan = plan with { KubernetesVersion = target };
                job.Step = $"Kubernetes {target} verified across {nodes.Length} nodes";
            }
            else
            {
                async Task<(Node[], Node, MaintenanceNode)> InspectNode()
                {
                    var nodes = await UpgradeNodes(job, connection, ct);
                    var vmNode = nodes.Single(n => n.Name == intent.Vm);
                    var report = await MaintenanceTool.Inspect(dir, plan, nodes, ct);
                    var selected = report.Nodes.Single(n => n.Vm == vmNode.Name);
                    if (intent.Identity != null && selected.Identity != intent.Identity)
                        throw new SafeError("The Kubernetes node was replaced. Verify its original UID.");
                    if (intent.Action != MaintenanceAction.Uncordon && report.Nodes.Any(n => n.Vm != intent.Vm && n.Cordoned))
                        throw new SafeError("Restore scheduling on the other cordoned node before starting more maintenance.");
                    if (await RollbackTool.Boot(dir, vmNode, nodes, ct) != selected.Boot ||
                        await Upgrader.Version(dir, vmNode, nodes, ct) != plan.TalosVersion)
                        throw new SafeError("Talos boot or version differs from Kubernetes and deployment records.");
                    return (nodes, vmNode, selected);
                }

                var (nodes, node, current) = await InspectNode();
                if (intent.Phase == MaintenancePhase.Review)
                {
                    intent = intent with { Boot = current.Boot, Identity = current.Identity, WasCordoned = current.Cordoned };
                    if (!current.Cordoned && intent.Action != MaintenanceAction.Uncordon)
                        await Upgrader.Healthy(dir, plan, nodes, ct);
                }
                if (intent.Phase is MaintenancePhase.Review or MaintenancePhase.Draining or MaintenancePhase.Applying &&
                    current.Boot != intent.Boot)
                    throw new SafeError("The node rebooted outside the maintenance checkpoint. Check the VM console.");

                if (intent.Action is MaintenanceAction.Cordon or MaintenanceAction.Uncordon)
                {
                    var enable = intent.Action == MaintenanceAction.Uncordon;
                    if (current.Cordoned == enable)
                    {
                        await Save(MaintenancePhase.Applying, "Updating scheduling · " + node.Name);
                        await MaintenanceTool.Schedule(dir, plan, current.Identity, enable, ct);
                    }
                    (_, _, current) = await InspectNode();
                    if (current.Cordoned == enable) throw new SafeError("Kubernetes has not confirmed the requested scheduling state.");
                    job.Step = node.Name + (enable ? " · scheduling enabled" : " · cordoned");
                }
                else if (intent.Action is MaintenanceAction.Drain or MaintenanceAction.Reboot)
                {
                    if (intent.Phase is MaintenancePhase.Review or MaintenancePhase.Draining)
                    {
                        if (!current.Cordoned || !await MaintenanceTool.Drained(dir, plan, current.Identity, ct))
                        {
                            await Save(MaintenancePhase.Draining, "Cordoning and draining · " + node.Name);
                            await RollbackTool.Drain(dir, plan, current.Identity, ct);
                        }
                        (nodes, node, current) = await InspectNode();
                        if (!current.Cordoned || current.Boot != intent.Boot || !await MaintenanceTool.Drained(dir, plan, current.Identity, ct))
                            throw new SafeError("Cannot prove the original node was drained. Check evictions, pod budgets and scheduling.");
                        if (intent.Action == MaintenanceAction.Reboot)
                        {
                            await Save(MaintenancePhase.Rebooting, "Rebooting · " + node.Name);
                            await MaintenanceTool.Reboot(dir, node, nodes, ct);
                            await Save(MaintenancePhase.Rebooting, "Waiting for a new kernel boot and Ready state · " + node.Name);
                            for (var attempt = 0; attempt < 30; attempt++)
                            {
                                try
                                {
                                    (nodes, node, current) = await InspectNode();
                                    if (current.Boot != intent.Boot) break;
                                }
                                catch (SafeError) when (attempt < 29) { }
                                await Task.Delay(TimeSpan.FromSeconds(10), ct);
                            }
                        }
                    }
                    if (intent.Action == MaintenanceAction.Reboot)
                    {
                        if (current.Boot == intent.Boot) throw new SafeError("No new kernel boot has been observed.");
                        if (!intent.WasCordoned && current.Cordoned)
                        {
                            await Save(MaintenancePhase.Restoring, "Restoring scheduling · " + node.Name);
                            await MaintenanceTool.Schedule(dir, plan, current.Identity, true, ct);
                            (nodes, node, current) = await InspectNode();
                        }
                        if (current.Cordoned != intent.WasCordoned) throw new SafeError("Verify scheduling after reboot.");
                        if (!current.Cordoned) await Upgrader.Healthy(dir, plan, nodes, ct);
                        job.Step = node.Name + (current.Cordoned ? " · rebooted and still cordoned" : " · rebooted and Ready");
                    }
                    else job.Step = node.Name + " · drained and cordoned";
                }
                else throw new SafeError("Unknown maintenance action.");
            }
        }
        finally { Directory.Delete(dir, true); }

        job.Plan = plan with { Maintenance = null };
        job.Status = "Complete";
        job.Record(job.Step);
        await db.SaveChangesAsync(ct);
    }
}
