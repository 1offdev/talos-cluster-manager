using Microsoft.EntityFrameworkCore;

namespace Manager;

public partial class ConsoleService
{
    public async Task<DiscoveredCluster[]> DiscoverClusters(Placement scope, CancellationToken ct)
    {
        await using var db = await Authorized();
        if (vm is not INodeInventory source) throw new SafeError("vCenter discovery is unavailable.");
        var c = vault.Read(await db.Admins.SingleAsync(ct), selectedEndpoint);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        try { return await source.DiscoverClusters(c, scope, limit.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new SafeError("Discovery timed out. Choose a smaller VM folder or check vCenter connectivity.");
        }
    }

    private static readonly SemaphoreSlim InventorySlots = new(3);

    public async Task<bool> ReconcileNodes(int id, CancellationToken ct)
    {
        await using var db = await Authorized();
        if (vm is not INodeInventory source) return false;
        var job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == id && j.Status == "Complete", ct);
        if (job == null) return false;
        var c = vault.Read(await db.Admins.SingleAsync(ct), job.Plan.VCenter);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(45));
        await InventorySlots.WaitAsync(limit.Token);
        try
        {
            var observed = await source.ReadNodes(c, job.Plan, job.Nodes, limit.Token);
            var changed = await RecordNodes(db, job, observed, ct);
            if (observed.Any(n => n.Ip == null))
                throw new SafeError("Some VM addresses are missing or ambiguous. Check power and DHCP.");
            return changed;
        }
        finally { InventorySlots.Release(); }
    }

    internal static async Task<bool> RecordNodes(Store db, Job job, Node[] observed, CancellationToken ct)
    {
        var original = job.Resources;
        var journal = job.Journal;
        var nodes = job.Nodes;
        if (job.Status != "Complete" || nodes.Length != observed.Length ||
            observed.Any(n => n.Id == null || n.Removed || n.Removing || n.Mac == null) ||
            observed.Select(n => n.Id).Distinct().Count() != nodes.Length ||
            observed.Select(n => n.Mac).Distinct().Count() != nodes.Length)
            throw new SafeError("Cannot verify unique VM and network adapter identities.");
        for (int i = 0; i < nodes.Length; i++)
        {
            var previous = nodes[i];
            var current = observed[i];
            if (previous.Id != current.Id || previous.Name != current.Name || previous.Control != current.Control ||
                previous.DiskIdentity != null && previous.DiskIdentity != current.DiskIdentity)
                throw new SafeError("VM identity changed while refreshing network addresses.");
            // Keep the last verified lease when VMware Tools reports no unique address.
            var ip = current.Ip ?? previous.Ip;
            if (ip == previous.Ip && current.Mac == previous.Mac) continue;
            nodes[i] = previous with
            {
                Ip = ip,
                PreviousIp = ip != previous.Ip ? previous.Ip : previous.PreviousIp,
                Mac = current.Mac
            };
            job.Record($"vCenter · {current.Name} · IP {previous.Ip ?? "unknown"} → {ip ?? "unknown"} · MAC {previous.Mac ?? "unknown"} → {current.Mac}");
        }
        var ips = nodes.Where(n => n.Ip != null).Select(n => n.Ip).ToArray();
        if (ips.Contains(job.Vip) || ips.Distinct().Count() != ips.Length)
            throw new SafeError("Conflicting IPs reported by vCenter. Check DHCP reservations and the VIP.");
        if (journal == job.Journal) return false;
        job.Nodes = nodes;

        // Another dashboard or a teardown may have advanced the job during vCenter reads.
        return await db.Jobs.Where(j => j.Id == job.Id && j.Status == "Complete" &&
            j.Resources == original && j.Journal == journal && j.Intent == job.Intent)
            .ExecuteUpdateAsync(set => set.SetProperty(j => j.Resources, job.Resources)
                .SetProperty(j => j.Journal, job.Journal).SetProperty(j => j.Updated, job.Updated), ct) == 1;
    }
}
