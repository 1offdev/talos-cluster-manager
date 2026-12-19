using Microsoft.EntityFrameworkCore;

namespace Manager;

public enum MaintenanceAction { Cordon, Drain, Uncordon, Reboot, UpgradeKubernetes, AddWorker, RemoveWorker, ReplaceWorker, RotateClients }
public enum MaintenancePhase { Review, Applying, Draining, Rebooting, Restoring, Verifying, Importing, Configuring, Joining, DeletingVm, DeletingNode }

public record MaintenanceIntent(MaintenanceAction Action, string? Vm, string? Target,
    MaintenancePhase Phase = MaintenancePhase.Review, KubernetesIdentity? Identity = null,
    Guid? Boot = null, bool WasCordoned = false, WorkerChange? Worker = null, KubernetesProgress? Progress = null)
{
    public static string? NextKubernetes(string current) => current == "1.37.0" ? "1.37.1" : null;
    public string Description => Action switch
    {
        MaintenanceAction.UpgradeKubernetes => $"Upgrade Kubernetes to {Target}",
        MaintenanceAction.RotateClients => "Rotate Kubernetes and Talos client credentials",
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
            MaintenanceAction.RotateClients => ClusterAction.None, // Administrator only. No cluster grant can satisfy this.
            MaintenanceAction.UpgradeKubernetes => ClusterAction.Upgrade,
            MaintenanceAction.AddWorker or MaintenanceAction.RemoveWorker => ClusterAction.Scale,
            MaintenanceAction.ReplaceWorker => ClusterAction.Replace,
            _ => ClusterAction.Maintain
        };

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
        await using var db = await Authorized(reviewed.Id, RequiredAction(action));
        var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == reviewed.Id, ct);
        CheckMaintenanceJob(job, reviewed, action);
        if (job.Status is not ("Complete" or "Maintenance paused"))
            throw new SafeError("Wait for the current operation to finish.");
        var report = await dispatcher.ReviewMaintenance(db, job, ct);
        await using var check = await Authorized(reviewed.Id, RequiredAction(action));
        return report;
    }

    public async Task QueueMaintenance(Job reviewed, MaintenanceAction action, string? vmName,
        string confirmation, bool accepted, MaintenanceWindow? window = null)
    {
        await using var db = await factory.CreateDbContextAsync();
        await using var tx = await db.Database.BeginTransactionAsync();
        await RequireAccess(db, reviewed.Id, RequiredAction(action));
        await IntegrationWorker.RequireIdle(db, reviewed.Id);
        var job = await db.Jobs.SingleAsync(j => j.Id == reviewed.Id);
        PrepareMaintenance(job, reviewed, action, vmName, confirmation, accepted, (await Principal()).Identity?.Name ?? "operator");
        await Schedule(job, window);
        await Approve(db, job, job.Plan.Maintenance!.Description);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }

    internal static void PrepareMaintenance(Job job, Job reviewed, MaintenanceAction action, string? vmName,
        string confirmation, bool accepted, string actor = "operator")
    {
        CheckMaintenanceJob(job, reviewed, action);
        var plan = job.Plan;
        var upgrade = action == MaintenanceAction.UpgradeKubernetes;
        var target = upgrade ? MaintenanceIntent.NextKubernetes(plan.KubernetesVersion) : null;
        var clusterWide = upgrade || action is MaintenanceAction.AddWorker or MaintenanceAction.RotateClients;
        if (upgrade && target == null || (clusterWide ? vmName != null : !job.Nodes.Any(n => n.Name == vmName)))
            throw new SafeError("Choose a recorded VM or a supported Kubernetes patch.");
        var expected = action is MaintenanceAction.ReplaceWorker or MaintenanceAction.RemoveWorker
            ? $"DELETE {vmName}" : clusterWide ? job.Name : vmName;
        if (!accepted || confirmation != expected)
            throw new SafeError("Review the risks and enter the exact confirmation name.");
        if (job.Status == "Complete" && plan.Maintenance == null)
            plan = plan with { Maintenance = new(action, vmName, target, Worker: WorkerChange.Create(job, action, vmName)) };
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
        await using var db = await Authorized(reviewed.Id, RequiredAction(action));
        var job = await db.Jobs.SingleAsync(j => j.Id == reviewed.Id);
        if (job.Plan.Maintenance?.Action != action || job.Status is not ("Maintenance queued" or "Maintaining"))
            throw new SafeError("This operation is no longer active.");
        await dispatcher.StopMaintenance(db, job, (await Principal()).Identity!.Name!,
            () => RequireAccess(db, reviewed.Id, RequiredAction(action)));
    }

    public async Task DiscardMaintenance(Job reviewed)
    {
        var action = reviewed.Plan.Maintenance?.Action ?? throw new SafeError("Refresh the operation.");
        await using var db = await factory.CreateDbContextAsync();
        await using var tx = await db.Database.BeginTransactionAsync();
        await RequireAccess(db, reviewed.Id, RequiredAction(action));
        var job = await db.Jobs.SingleAsync(j => j.Id == reviewed.Id);
        CheckMaintenanceJob(job, reviewed, action);
        if (job.Status != "Maintenance paused" || job.Plan.Maintenance?.Phase != MaintenancePhase.Review)
            throw new SafeError("Work may have started. Reconcile the current state before continuing.");
        job.Plan = job.Plan with { Maintenance = null };
        job.Status = "Complete";
        job.Step = "Cancelled maintenance before any changes";
        job.Error = null;
        job.Record(job.Step);
        await Approve(db, job, "Cancel unstarted maintenance");
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }
}
