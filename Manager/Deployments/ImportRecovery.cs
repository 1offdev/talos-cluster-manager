using Microsoft.EntityFrameworkCore;

namespace Manager;

internal record ImportReview(string Node, DateTime Updated, string[] Privileges);

internal interface IImportInspection
{
    Task<string[]> InspectMissingImport(Connection connection, Plan target, Node node, CancellationToken ct);
}

public partial class ConsoleService
{
    internal Task<ImportReview> ReviewImport(int id) => InspectImport(id, null, "");

    internal Task ConfirmFailedImport(int id, ImportReview review, string confirmation) =>
        InspectImport(id, review, confirmation);

    private async Task<ImportReview> InspectImport(int id, ImportReview? review, string confirmation)
    {
        await using var db = await Authorized();
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == id, ct);
        if (job.Status is not ("Paused" or "Cancelled") || job.Importing == null || job.BootstrapStarted ||
            job.Plan.Imported || job.Plan.Folder?.Id == null || vm is not IImportInspection inspection)
            throw new SafeError("This deployment has no eligible unconfirmed import. Refresh deployment details.");
        var node = job.Nodes.Single(n => n.Name == job.Importing);
        if (node.Id != null || review != null && (review.Node != node.Name || review.Updated != job.Updated || confirmation != node.Name))
            throw new SafeError("Confirm the exact VM name from the current review.");
        var admin = await db.Admins.AsNoTracking().SingleAsync(ct);
        var connection = vault.Read(admin, job.Plan.VCenter);
        var target = job.Plan.Target();
        Vmware.VerifyParent(job.Plan.Placement);
        var privileges = await inspection.InspectMissingImport(connection, target, node, ct);
        var result = new ImportReview(node.Name, job.Updated, privileges);
        if (review == null) return result;
        if (!review.Privileges.SequenceEqual(privileges)) throw new SafeError("Task history changed. Review the failed import again.");
        await vm.Preflight(connection, target, job.Nodes, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var current = await db.Jobs.SingleAsync(j => j.Id == id, ct);
        if (!sessions.Valid(await Principal()) || (await db.Admins.SingleAsync(ct)).Credentials != admin.Credentials ||
            current.Status != job.Status || current.Updated != job.Updated || current.Importing != node.Name ||
            current.Intent != job.Intent || current.Resources != job.Resources)
            throw new SafeError("Deployment, connection or session changed. Refresh before continuing.");
        // Only this explicit, audited confirmation can release the unresolved import.
        // The dispatcher still verifies the folder, VM identity and placement before import.
        current.Importing = null;
        current.Error = null;
        current.Status = "Queued";
        current.Record("Administrator verified failed import and approved a new attempt for " + node.Name);
        await Audit.Write(db, "admin", "Approval", "Confirmed failed VM import and approved one new attempt", id);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return result;
    }
}
