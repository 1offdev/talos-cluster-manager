using Microsoft.EntityFrameworkCore;

namespace Manager;

public sealed partial class Dispatcher
{
    private async Task Teardown(Store db, Job job, CancellationToken ct)
    {
        if (job.Plan.Imported) throw new SafeError("Imported clusters are read-only.");
        if (job.Status != "Teardown queued")
            throw new SafeError("Teardown stopped. An in-flight deletion may have finished.");

        job.Status = "Destroying";
        job.Step = "Checking all recorded VM identities and disks";
        job.Record(job.Step);
        await db.SaveChangesAsync(ct);

        var connection = vault.Read(await db.Admins.SingleAsync(ct), job.Plan.VCenter);
        var original = job.Plan;
        Vmware.VerifyParent(original.Placement);
        if (original.Folder is { } folder)
        {
            var current = await vm.Folder(connection, original.Placement, folder.Name, ct);
            if (folder.Id == null || current.Id != folder.Id)
                throw new SafeError("The cluster VM folder moved or changed. Verify the original parent and folder ID.");
        }
        var plan = original.Target();
        var nodes = job.Nodes;
        var targets = Enumerable.Range(0, nodes.Length)
            .Where(i => nodes[i].Id != null && !nodes[i].Removed)
            .OrderBy(i => nodes[i].Control).ToArray();
        if (job.Importing != null || !nodes.Any(n => n.Id != null) || targets.Select(i => nodes[i].Id).Distinct().Count() != targets.Length)
            throw new SafeError("VM identities are incomplete or ambiguous.");

        // Check the whole set before deleting anything, then recheck each VM immediately before deletion.
        foreach (var i in targets)
        {
            var node = nodes[i];
            if (await vm.CheckDestroy(connection, plan, node, ct)) continue;
            if (!node.Removing)
                throw new SafeError($"Missing recorded VM {node.Name}. Verify vCenter access and inventory.");
            await MarkRemoved(i);
        }

        // Membership is still verifiable only while the VMs exist.
        await RemoveSeparationRules(db, job, connection, plan, nodes, ct);

        foreach (var i in targets)
        {
            if (nodes[i].Removed) continue;
            ct.ThrowIfCancellationRequested();
            nodes[i] = nodes[i] with { Removing = true };
            job.Nodes = nodes;
            job.Step = "Destroying " + nodes[i].Name;
            Audit.Step(db, job, "teardown", job.Step);
            job.Record(job.Step);
            await db.SaveChangesAsync(ct);
            await vm.Destroy(connection, plan, nodes[i], ct);
            await MarkRemoved(i);
        }

        job.Status = "Destroyed";
        job.Step = "Recorded VMs removed";
        job.Record(job.Step);
        job.Secrets = job.Generated = job.Talosconfig = job.Kubeconfig = null;
        // Release unique reservations. Original display values remain in the immutable plan.
        job.Name = job.Vip = $"#destroyed-{job.Id}";
        await db.SaveChangesAsync(ct);

        async Task MarkRemoved(int i)
        {
            nodes[i] = nodes[i] with { Removing = false, Removed = true };
            job.Nodes = nodes;
            job.Record($"Removed {nodes[i].Name} · {nodes[i].Id}");
            Audit.Step(db, job, "teardown", $"Confirmed removal of {nodes[i].Name}");
            await db.SaveChangesAsync(ct);
        }
    }
}
