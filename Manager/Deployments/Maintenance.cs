using Microsoft.EntityFrameworkCore;

namespace Manager;

public enum MaintenanceAction { Cordon, Drain, Uncordon, Reboot, UpgradeKubernetes, AddWorker, RemoveWorker, ReplaceWorker, RotateClients, ExpandControlPlane, ShrinkControlPlane }
public enum MaintenancePhase { Review, Applying, Draining, Rebooting, Restoring, Verifying, Importing, Configuring, Joining, DeletingVm, DeletingNode, CheckingControl, ResettingControl }

public record MaintenanceIntent(MaintenanceAction Action, string? Vm, string? Target,
    MaintenancePhase Phase = MaintenancePhase.Review, KubernetesIdentity? Identity = null,
    Guid? Boot = null, bool WasCordoned = false, WorkerChange? Worker = null, KubernetesProgress? Progress = null,
    ControlPlaneChange? ControlPlane = null)
{
    public static string? NextKubernetes(string current) => current == "1.37.0" ? "1.37.1" : null;
    public string Description => Action switch
    {
        MaintenanceAction.ExpandControlPlane => $"Expand control plane to three · {ControlPlane?.Summary}",
        MaintenanceAction.ShrinkControlPlane => $"Reduce control plane to one · {ControlPlane?.Summary}",
        MaintenanceAction.UpgradeKubernetes => $"Upgrade Kubernetes to {Target}",
        MaintenanceAction.RotateClients => "Rotate Kubernetes and Talos client credentials",
        MaintenanceAction.AddWorker when Worker is { } batch && (batch.Completed > 0 || batch.Remaining?.Length > 0) =>
            $"Add workers · {batch.New?.Group ?? "Default"} · {batch.Completed + 1} of {batch.Completed + 1 + (batch.Remaining?.Length ?? 0)} · {batch.New?.Name}",
        MaintenanceAction.AddWorker => $"Add worker {Worker?.New?.Name}",
        MaintenanceAction.ReplaceWorker => $"Replace {Vm} with {Worker?.New?.Name}",
        MaintenanceAction.RemoveWorker => $"Remove {Vm}",
        _ => $"{Action} {Vm}"
    };
}

public record MaintenanceNode(string Vm, KubernetesIdentity Identity, Guid Boot, string Kubelet, bool Cordoned);
public record MaintenanceReport(string Server, MaintenanceNode[] Nodes);

public partial class ConsoleService
{
    private static ClusterAction RequiredAction(MaintenanceAction action) =>
        action switch
        {
            MaintenanceAction.RotateClients or MaintenanceAction.ExpandControlPlane or MaintenanceAction.ShrinkControlPlane => ClusterAction.None, // Administrator only. No cluster grant can satisfy this.
            MaintenanceAction.UpgradeKubernetes => ClusterAction.Upgrade,
            MaintenanceAction.AddWorker or MaintenanceAction.RemoveWorker => ClusterAction.Scale,
            MaintenanceAction.ReplaceWorker => ClusterAction.Replace,
            _ => ClusterAction.Maintain
        };

    private Task<Store> AuthorizedMaintenance(int id, MaintenanceAction action) =>
        RequiredAction(action) == ClusterAction.None ? Authorized() : Authorized(id, RequiredAction(action));

    private async Task RequireMaintenance(Store db, int id, MaintenanceAction action)
    {
        if (RequiredAction(action) != ClusterAction.None)
            await RequireAccess(db, id, RequiredAction(action));
        else if (!sessions.Valid(await Principal()))
            throw new SafeError("An active local administrator session is required.");
    }

    private static void CheckMaintenanceJob(Job job, Job reviewed, MaintenanceAction action)
    {
        if (job.Status != reviewed.Status || job.Intent != reviewed.Intent || job.Resources != reviewed.Resources ||
            job.Updated != reviewed.Updated || job.Plan.Maintenance is { } saved && saved.Action != action)
            throw new SafeError("Cluster state changed. Refresh and review the operation again.");
        UpgradeIntent.Validate(job);
        if (job.Plan.Upgrade != null || !Enum.IsDefined(action))
            throw new SafeError("Finish any pending Talos operation first.");
    }

    public async Task<MaintenanceReport> ReviewMaintenance(Job reviewed, MaintenanceAction action, CancellationToken ct)
    {
        await using var db = await AuthorizedMaintenance(reviewed.Id, action);
        var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == reviewed.Id, ct);
        CheckMaintenanceJob(job, reviewed, action);
        if (job.Status is not ("Complete" or "Maintenance paused"))
            throw new SafeError("Wait for the current operation to finish.");
        var report = await dispatcher.ReviewMaintenance(db, job, ct);
        await using var check = await AuthorizedMaintenance(reviewed.Id, action);
        return report;
    }

    public async Task<Inventory> WorkerInventory(int id, CancellationToken ct)
    {
        await using var db = await Authorized();
        var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == id, ct);
        var connection = vault.Read(await db.Admins.SingleAsync(ct), job.Plan.VCenter);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(1));
        var inventory = await CheckVCenter("Inventory discovery", () => vm.DiscoverPlacement(connection, job.Plan.Placement, timeout.Token));
        await using var check = await Authorized();
        return inventory;
    }

    public async Task QueueMaintenance(Job reviewed, MaintenanceAction action, string? vmName,
        string confirmation, bool accepted, MaintenanceWindow? window = null, WorkerScale? scale = null)
    {
        await using var db = await factory.CreateDbContextAsync();
        await using var tx = await db.Database.BeginTransactionAsync();
        await RequireMaintenance(db, reviewed.Id, action);
        await IntegrationWorker.RequireIdle(db, reviewed.Id);
        var job = await db.Jobs.SingleAsync(j => j.Id == reviewed.Id);
        PrepareMaintenance(job, reviewed, action, vmName, confirmation, accepted, (await Principal()).Identity?.Name ?? "operator", scale);
        if (job.Plan.Maintenance?.Worker?.Definition != null && !sessions.Valid(await Principal()))
            throw new SafeError("Only the administrator can create a worker group or resume its creation.");
        await Schedule(job, window);
        await Approve(db, job, job.Plan.Maintenance!.Description);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    internal static void PrepareMaintenance(Job job, Job reviewed, MaintenanceAction action, string? vmName,
        string confirmation, bool accepted, string actor = "operator", WorkerScale? scale = null)
    {
        CheckMaintenanceJob(job, reviewed, action);
        var plan = job.Plan;
        if (scale != null && (action != MaintenanceAction.AddWorker || plan.Maintenance != null))
            throw new SafeError("Only a new worker addition can change group settings.");
        var upgrade = action == MaintenanceAction.UpgradeKubernetes;
        var target = upgrade ? MaintenanceIntent.NextKubernetes(plan.KubernetesVersion) : null;
        var controls = action is MaintenanceAction.ExpandControlPlane or MaintenanceAction.ShrinkControlPlane;
        var clusterWide = controls || upgrade || action is MaintenanceAction.AddWorker or MaintenanceAction.RotateClients;
        if (upgrade && target == null || (clusterWide ? vmName != null : !job.Nodes.Any(n => n.Name == vmName)))
            throw new SafeError("Choose a recorded VM or a supported Kubernetes patch.");
        var expected = controls ? ControlPlaneChange.Confirmation(job, action) : action is MaintenanceAction.ReplaceWorker or MaintenanceAction.RemoveWorker
            ? $"DELETE {vmName}" : clusterWide ? job.Name : vmName;
        if (!accepted || confirmation != expected)
            throw new SafeError("Review the risks and enter the exact confirmation name.");
        if (job.Status == "Complete" && plan.Maintenance == null)
            plan = plan with { Maintenance = new(action, vmName, target, Worker: WorkerChange.Create(job, action, vmName, scale),
                ControlPlane: controls ? ControlPlaneChange.Create(job, action) : null) };
        else if (job.Status != "Maintenance paused" || plan.Maintenance == null ||
            plan.Maintenance.Vm != vmName || plan.Maintenance.Target != target)
            throw new SafeError("Wait for the active operation or review the paused operation.");
        job.Plan = plan;
        job.Status = "Maintenance queued";
        job.Step = "Waiting for checks · " + plan.Maintenance!.Description;
        job.Error = null;
        job.Record(actor + " confirmed maintenance · " + plan.Maintenance.Description);
    }

    public async Task StopMaintenance(Job reviewed)
    {
        var action = reviewed.Plan.Maintenance?.Action ?? throw new SafeError("Refresh the operation.");
        await using var db = await AuthorizedMaintenance(reviewed.Id, action);
        var job = await db.Jobs.SingleAsync(j => j.Id == reviewed.Id);
        if (job.Plan.Maintenance?.Worker?.Definition != null && !sessions.Valid(await Principal()))
            throw new SafeError("Only the administrator can stop worker group creation.");
        if (job.Plan.Maintenance?.Action != action || job.Status is not ("Maintenance queued" or "Maintaining"))
            throw new SafeError("This operation is no longer active.");
        await dispatcher.StopMaintenance(db, job, (await Principal()).Identity!.Name!,
            () => RequireMaintenance(db, reviewed.Id, action));
    }

    public async Task DiscardMaintenance(Job reviewed)
    {
        var action = reviewed.Plan.Maintenance?.Action ?? throw new SafeError("Refresh the operation.");
        await using var db = await factory.CreateDbContextAsync();
        await using var tx = await db.Database.BeginTransactionAsync();
        await RequireMaintenance(db, reviewed.Id, action);
        var job = await db.Jobs.SingleAsync(j => j.Id == reviewed.Id);
        CheckMaintenanceJob(job, reviewed, action);
        if (job.Plan.Maintenance?.Worker?.Definition != null && !sessions.Valid(await Principal()))
            throw new SafeError("Only the administrator can discard worker group creation.");
        if (job.Status != "Maintenance paused" || job.Plan.Maintenance?.Phase != MaintenancePhase.Review)
            throw new SafeError("Work may have started. Reconcile the current state before continuing.");
        job.Plan = job.Plan with { Maintenance = null };
        job.Status = "Complete";
        job.Step = reviewed.Plan.Maintenance?.Worker is { Completed: > 0 } batch
            ? $"Cancelled remaining additions · kept {batch.Completed} verified workers"
            : "Cancelled maintenance before any changes";
        job.Error = null;
        job.Record(job.Step);
        await Approve(db, job, job.Step);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }
}
