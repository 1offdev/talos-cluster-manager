using Microsoft.EntityFrameworkCore;

namespace Manager;

// Setup receipts are independent of editable deployment profiles. Read-only
// grants permit browsing ancestors but never make them placement targets.
internal sealed record PlacementAccess(HashSet<string> Folders, HashSet<string> Pools,
    HashSet<string> Stores, HashSet<string> Networks)
{
    public static async Task<PlacementAccess?> Load(IDbContextFactory<Store>? stores, string instance, string username, CancellationToken ct)
    {
        // Attended setup inspects the entire visible inventory with its own credentials.
        if (stores == null) return null;
        var parts = username.Trim().Split('\\');
        var principal = parts.Length == 2 ? $"{parts[1]}@{parts[0]}" : username.Trim();
        await using var db = await stores.CreateDbContextAsync(ct);
        var entries = await db.Database.SqlQuery<string>($"""
            SELECT Resource AS Value FROM SetupInventory WHERE Instance={instance} AND Principal={principal}
            """).ToArrayAsync(ct);
        if (entries.Length == 0) return null;

        HashSet<string> Targets(string role)
        {
            var prefix = $"role:{role}:";
            var ids = entries.Where(e => e.StartsWith(prefix, StringComparison.Ordinal)).Select(e => e[prefix.Length..]).ToHashSet();
            return entries.Where(e => e.StartsWith("grant:", StringComparison.Ordinal) && ids.Contains(e.Split(':')[^1]))
                .Select(e => e[6..e.LastIndexOf(':')]).ToHashSet();
        }
        return new(Targets("TCM-VMs"), Targets("TCM-Compute"), Targets("TCM-Storage"), Targets("TCM-Network"));
    }

    public static SafeError Outside() => new("Placement is outside the service account’s assigned folders, resource pools, storage or networks. Refresh inventory and check the vCenter administrator’s grants.");

    public async Task Verify(Govc vc, Placement p, string? clusterFolder)
    {
        if (!Pools.Contains(p.Pool) || !Stores.Contains(p.Datastore) || !Networks.Contains(p.Network))
            throw Outside();
        if (Folders.Contains(p.Folder)) return;
        if (p.Folder != clusterFolder || !Folders.Contains((await vc.Read(p.Folder, "parent")).Ref("parent")))
            throw Outside();
    }
}

public sealed partial class Vmware
{
    private async Task CheckScope(Govc vc, Connection c, Placement p, string? clusterFolder, CancellationToken ct)
    {
        var access = await PlacementAccess.Load(stores, p.Datacenter.Split('/')[0], c.Username, ct);
        if (access != null) await access.Verify(vc, p, clusterFolder);
    }
}
