using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Manager;

internal static partial class SetupEndpoints
{
    private static async Task<Placement[]> CleanupLocations(Store db, string url, CancellationToken ct)
    {
        var profiles = await Profiles.List(db, url);
        if (profiles.Length > 0) return profiles.Select(x => x.Placement).ToArray();

        // An older installation may only have the original deployment intent left.
        var intents = await db.Jobs.AsNoTracking().Where(j => j.Status == "Destroyed")
            .OrderByDescending(j => j.Id).Select(j => j.Intent).Take(100).ToArrayAsync(ct);
        return intents.Select(json => JsonSerializer.Deserialize<Plan>(json)!)
            .Where(p => !p.Imported && p.VCenter == url).Select(p => p.Placement).Distinct().ToArray();
    }
}

internal sealed partial class VCenterSetup
{
    private static string Unique(IEnumerable<string> ids)
    {
        var values = ids.Distinct().Take(2).ToArray();
        return values.Length == 1 ? values[0] : "";
    }

    // Environment pools are siblings. The owner identifies the compute resource,
    // even when multiple hosts and clusters each expose a pool named Resources.
    internal static (string Owner, string Parent) PoolLayout(ManagedObject[] pools, SetupTemplate template)
    {
        if (!template.CreatePools || template.Environments.Length is < 1 or > 8) return ("", "");
        var names = template.Environments.Select(template.PoolName).ToHashSet();
        var matches = pools.Where(p => p.Id.StartsWith("ResourcePool:", StringComparison.Ordinal))
            .GroupBy(p => (Owner: p.Ref("owner"), Parent: p.Ref("parent")))
            .Where(group => names.IsSubsetOf(group.Select(p => p.Text("name"))))
            .Select(group => group.Key).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : ("", "");
    }

    internal async Task<Placement> SuggestParents(Inventory inventory, Placement selected, Placement[] locations, SetupTemplate template)
    {
        static string Visible(string id, Resource[] choices) => choices.Any(r => r.Id == id) ? id : "";
        var dc = Visible(Unique(locations.Select(x => x.Datacenter)), inventory.Datacenters);
        var hint = new Placement(Datacenter: dc);
        if (selected.Datacenter == "") return hint;

        var folders = inventory.Folders;
        var paths = folders.Select(f => f.Name).ToHashSet();
        var roots = folders.Where(f => f.Name.EndsWith("/" + template.Folder, StringComparison.Ordinal) &&
            template.Environments.All(name => paths.Contains(f.Name + "/" + name)));
        var parentPath = Unique(roots.Select(f => f.Name[..f.Name.LastIndexOf('/')]));
        var folder = Unique(folders.Where(f => f.Name == parentPath).Select(f => f.Id));

        var pools = await vc.List("p", selected.Datacenter.Split('/').Last(), "name", "owner", "parent");
        var layout = PoolLayout(pools, template);
        var saved = locations.Where(x => x.Datacenter == selected.Datacenter).ToArray();
        var compute = Visible(layout.Owner, inventory.Computes);
        if (compute == "") compute = Visible(Unique(saved.Select(x => x.Compute)), inventory.Computes);
        hint = hint with { Compute = compute, Folder = folder };
        if (selected.Compute == "") return hint;

        var placements = saved.Where(x => x.Compute == selected.Compute).ToArray();
        var pool = layout.Owner == selected.Compute ? layout.Parent : "";
        if (pool == "")
            pool = Unique(placements.Select(x => template.CreatePools
                ? pools.FirstOrDefault(p => p.Id == x.Pool)?.Ref("parent") ?? "" : x.Pool));
        if (folder == "" && placements.Length > 0)
        {
            // Custom layouts may differ from the current template defaults.
            var parents = await vc.List("f", selected.Datacenter.Split('/').Last(), "parent");
            string Parent(string id) => parents.FirstOrDefault(x => x.Id == id)?.Ref("parent") ?? "";
            folder = Visible(Unique(placements.Select(x => Parent(Parent(x.Folder)))), folders);
        }
        return hint with
        {
            Folder = folder,
            Pool = Visible(pool, inventory.Pools),
            Network = Visible(Unique(placements.Select(x => x.Network)), inventory.Networks),
            Datastore = Visible(Unique(placements.Select(x => x.Datastore)), inventory.Datastores)
        };
    }
}
