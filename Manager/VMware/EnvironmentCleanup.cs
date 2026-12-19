using System.Text.Json;
using System.Text.RegularExpressions;

namespace Manager;

internal record CleanupOptions(bool Folders, bool Pools, bool Roles, bool Account);
internal record CleanupItem(string Kind, string Key, string Id, string Name, string Parent, int RoleId, string Origin, string? Keep,
    string? Principal = null, string? InventoryPath = null)
{
    internal bool Remove => Keep == null;
}
internal record CleanupPlan(SetupPlan Layout, CleanupItem[] Items, string PoolPath);

internal sealed partial class VCenterSetup
{
    private sealed record Permission(string Principal, bool Group, int RoleId, bool Propagate)
    {
        public bool Matches(string principal)
        {
            var parts = principal.Split('@');
            return !Group && (principal.Equals(Principal, StringComparison.OrdinalIgnoreCase) ||
                (parts[1] + "\\" + parts[0]).Equals(Principal, StringComparison.OrdinalIgnoreCase));
        }
    }

    private async Task<Permission[]> Permissions(string? target = null)
    {
        var raw = await vc.Run(target == null ? ["role.usage", "-i", "-json"] :
            ["permissions.ls", "-i", "-a=false", "-json", target]);
        var data = JsonSerializer.Deserialize<JsonElement>(raw);
        if (!data.TryGetProperty("Roles", out var roles) || roles.ValueKind != JsonValueKind.Array)
            throw new SafeError("Cannot verify role assignments. Check administrator visibility.");
        if (!data.TryGetProperty("Permissions", out var entries) || entries.ValueKind == JsonValueKind.Null) return [];
        return entries.EnumerateArray().Select(e => new Permission(e.GetProperty("principal").GetString()!,
            e.GetProperty("group").GetBoolean(), e.GetProperty("roleId").GetInt32(), e.GetProperty("propagate").GetBoolean())).ToArray();
    }

    // Resolve by managed reference only. Never send a display path back as a govc selector.
    private async Task<Dictionary<string, string>> ContainerPaths(IEnumerable<string> references)
    {
        var ids = references.Distinct().ToArray();
        if (ids.Length == 0) return [];
        if (ids.Any(id => !Regex.IsMatch(id, @"\A(Folder|ResourcePool):[A-Za-z0-9_-]+\z")))
            throw new SafeError("Unexpected folder or pool reference. Review placement again.");
        var result = new Dictionary<string, string>();
        foreach (var batch in ids.Chunk(64))
        {
            var json = await vc.Run(["ls", "-L", "-l", "-json", .. batch]);
            var data = JsonSerializer.Deserialize<JsonElement>(json);
            foreach (var entry in data.GetProperty("elements").EnumerateArray())
            {
                var id = ManagedObject.Reference(entry.GetProperty("Object"));
                var path = entry.GetProperty("Path").GetString();
                if (!batch.Contains(id) || path == null || !path.StartsWith('/') || path.Any(char.IsControl) || !result.TryAdd(id, path))
                    throw new SafeError("Ambiguous inventory path. Check folder and pool visibility in vCenter.");
            }
        }
        if (result.Count != ids.Length) throw new SafeError("Missing inventory path. Check folder and pool visibility in vCenter.");
        return result;
    }

    private async Task VerifyPath(CleanupItem item)
    {
        if (item.InventoryPath == null || (await ContainerPaths([item.Id]))[item.Id] != item.InventoryPath)
            throw new SafeError($"Inventory path changed for {item.Id}. Check its ancestors and review again.");
    }

    private async Task CheckContainer(string id, string parent, string name, IEnumerable<string> allowed)
    {
        var pool = id.StartsWith("ResourcePool:", StringComparison.Ordinal);
        if (!Regex.IsMatch(id, @"\A(Folder|ResourcePool):[A-Za-z0-9_-]+\z")) throw new SafeError("Unexpected inventory reference.");
        var item = await vc.Read(id, pool ? ["parent", "name", "vm", "resourcePool"] : ["parent", "name", "childEntity"]);
        var children = pool ? item.CheckedRefs("vm").Concat(item.CheckedRefs("resourcePool")) : item.CheckedRefs("childEntity");
        if (item.Text("name") != name || item.Ref("parent") != parent || children.Except(allowed).Any())
            throw new SafeError($"Cleanup blocked. {name} moved, changed or contains unexpected objects. Inspect {id} in vCenter.");
    }

    internal async Task<CleanupPlan> InspectCleanup(SetupRequest request, CleanupOptions options,
        Dictionary<string, string> origins, Plan[] destroyed)
    {
        return await InspectCleanup(await Review(request, cleanup: true), options, origins, destroyed);
    }

    internal async Task<CleanupPlan> InspectCleanup(SetupPlan layout, CleanupOptions options,
        Dictionary<string, string> origins, Plan[] destroyed)
    {
        var request = layout.Request;
        var p = request.Parent;
        var roles = await CheckRoles();
        var all = await Permissions();
        var grants = new List<CleanupItem>();
        var containers = new List<CleanupItem>();
        var retained = new HashSet<string>();
        var legacy = origins.Count == 0;
        var principal = layout.Principal;
        string Origin(string key) => origins.GetValueOrDefault(key, "Unverified");
        string? Keep(string key, bool selected) => !selected ? "Not selected" :
            Origin(key) == "Reused" ? "Reused during setup" :
            !legacy && !origins.ContainsKey(key) ? "No matching setup record" : null;

        async Task Scope(string id, string role, bool propagate = false)
        {
            var permissions = await Permissions(id);
            if (permissions.Any(a => !a.Matches(principal))) retained.Add(id);
            var own = permissions.SingleOrDefault(a => a.Matches(principal));
            if (own == null) return;
            if (!roles.TryGetValue(role, out var roleId) || own.RoleId != roleId || own.Propagate != propagate)
                throw new SafeError($"Unexpected direct permission on {id}. Check the selected parents and service account.");
            var key = $"grant:{id}:{roleId}";
            var keep = Keep(key, true);
            if (keep != null) retained.Add(id);
            grants.Add(new("Permission", key, id, role, "", roleId, Origin(key), keep, own.Principal));
        }

        async Task Container(string id, string name, string parent, bool selected, string[] children, string? history = null)
        {
            await CheckContainer(id, parent, name, children);
            var reason = history switch
            {
                null => Keep(id, selected),
                "Reused" => "Existing deployment folder",
                _ => selected ? null : "Not selected"
            };
            if (retained.Contains(id)) reason = "Other direct permissions remain";
            if (children.Any(retained.Contains)) reason = "Contains retained resources";
            if (reason != null) retained.Add(id);
            containers.Add(new(id.StartsWith("Folder:") ? "Folder" : "Pool", id, id, name, parent, 0,
                history ?? Origin(id), reason));
        }

        foreach (var id in layout.Browse) await Scope(id, "ReadOnly");
        await Scope(p.Datastore, "TCM-Storage");
        await Scope(p.Network, "TCM-Network");
        if (!request.Template.CreatePools) await Scope(p.Pool, "TCM-Compute");
        foreach (var target in layout.Targets)
        {
            if (request.Template.CreatePools && target.Pool is { } pool)
            {
                await Scope(pool, "TCM-Compute");
                var pools = (await vc.Read(pool, "resourcePool")).CheckedRefs("resourcePool");
                foreach (var nested in pools.Order())
                {
                    var match = destroyed.FirstOrDefault(d => !d.Imported && d.Placement.Datacenter == p.Datacenter &&
                        d.Placement.Compute == p.Compute && d.Placement.Pool == nested &&
                        d.NewPool?.Parent == pool && d.NewPool.Id == nested);
                    if (match?.NewPool == null || !nested.StartsWith("ResourcePool:", StringComparison.Ordinal))
                        throw new SafeError($"Cleanup blocked. Unexpected child pool {nested}. Inspect its contents and ownership.");
                    if ((await Permissions(nested)).Length != 0) retained.Add(nested);
                    await Container(nested, match.NewPool.Name, pool, options.Pools, [], "Destroyed deployment");
                }
                await Container(pool, request.Template.PoolName(target.Name), p.Pool, options.Pools, pools);
            }
            if (target.Folder is not { } folder) continue;
            await Scope(folder, "TCM-VMs", true);
            var children = (await vc.Read(folder, "childEntity")).CheckedRefs("childEntity");
            foreach (var child in children.Order())
            {
                var history = destroyed.Where(d => !d.Imported && d.Placement.Datacenter == p.Datacenter &&
                    d.Placement.Folder == folder && d.Folder?.Id == child).Select(d => d.Folder!).ToArray();
                if (history.Length == 0 || !child.StartsWith("Folder:", StringComparison.Ordinal))
                    throw new SafeError($"Cleanup blocked. {target.Name} contains an unrecognized object. Inspect {child} first.");
                if ((await Permissions(child)).Length != 0) retained.Add(child);
                var origin = history.Any(f => f.CreatedByManager == true) ? "Destroyed deployment" :
                    history.Any(f => f.CreatedByManager == false || f.Occupied) ? "Reused" : "Unverified deployment folder";
                await Container(child, history[0].Name, folder, options.Folders, [], origin);
            }
            await Container(folder, target.Name, layout.Root!, options.Folders, children);
        }
        if (layout.Root is { } root)
        {
            await Scope(root, "ReadOnly");
            await Container(root, request.Template.Folder, p.Folder, options.Folders,
                layout.Targets.Select(x => x.Folder).OfType<string>().ToArray());
        }

        // Older installations have no ownership ledger. Never infer ownership from names alone.
        if (legacy)
        {
            if (!layout.Request.Resume)
                throw new SafeError($"Local SSO account {principal} was not found. Check the original username and vCenter.");
            if (layout.Root == null)
                throw new SafeError($"Managed folder “{request.Template.Folder}” was not found under {layout.Labels[2]}. Verify Placement and the original layout.");
            var missing = new List<string>();
            void RequireGrant(string? id, string role, string label)
            {
                if (id == null) missing.Add($"{label} was not found");
                else if (!grants.Any(g => g.Id == id && g.Name == role)) missing.Add($"{role} on {label} ({id})");
            }
            foreach (var target in layout.Targets)
            {
                RequireGrant(target.Folder, "TCM-VMs", $"folder {target.Name}");
                if (request.Template.CreatePools)
                    RequireGrant(target.Pool, "TCM-Compute", $"pool {request.Template.PoolName(target.Name)}");
            }
            if (!request.Template.CreatePools) RequireGrant(p.Pool, "TCM-Compute", $"pool {layout.Labels[3]}");
            RequireGrant(p.Datastore, "TCM-Storage", $"datastore {layout.Labels[4]}");
            RequireGrant(p.Network, "TCM-Network", $"network {layout.Labels[5]}");
            RequireGrant(layout.Root, "ReadOnly", request.Template.Folder);
            foreach (var id in layout.Browse) RequireGrant(id, "ReadOnly", "inventory object");
            if (missing.Count > 0)
                throw new SafeError($"Cannot verify the original setup for {principal}. Missing objects or direct permissions: " +
                    string.Join(" · ", missing.Take(8)) + (missing.Count > 8 ? $" and {missing.Count - 8} more" : "") +
                    ". Check Placement and the account’s direct permissions in vCenter. No changes made.");
        }
        if (all.Count(a => a.Matches(principal)) != grants.Count)
            throw new SafeError("Service account permissions extend outside the selected layout. Check other environments and direct assignments first.");

        var paths = await ContainerPaths(containers.SelectMany(c => new[] { c.Id, c.Parent }).Append(p.Pool)
            .Concat(grants.Where(g => g.Id.StartsWith("Folder:") || g.Id.StartsWith("ResourcePool:")).Select(g => g.Id)));
        foreach (var container in containers)
            if (paths[container.Id] != paths[container.Parent] + "/" + container.Name)
                throw new SafeError($"Inventory path changed for {container.Id}. Review placement again.");
        var items = grants.Concat(containers).Select(item => item with { InventoryPath = paths.GetValueOrDefault(item.Id) }).ToList();
        foreach (var role in Roles.Keys)
        {
            if (!roles.TryGetValue(role, out var id)) continue;
            var key = $"role:{role}:{id}";
            var reason = Keep(key, options.Roles);
            if (all.Count(a => a.RoleId == id) != grants.Count(g => g.Remove && g.RoleId == id))
                reason = "Shared or still assigned";
            items.Add(new("Role", key, id.ToString(), role, "", id, Origin(key), reason));
        }
        if (layout.Request.Resume)
        {
            var reason = grants.Any(g => !g.Remove) ? "Permissions retained" : Keep("account", options.Account);
            items.Add(new("Account", "account", principal, principal, "", 0, Origin("account"), reason));
        }
        if (!items.Any(i => i.Remove)) throw new SafeError("No eligible resources selected. Reused or shared resources are protected.");
        // The review must remain valid when only free space changes.
        var datastore = Regex.Replace(layout.Labels[4], @" \(\d+ GiB free\)$", "");
        return new(layout with { Labels = [.. layout.Labels.Take(4), datastore, layout.Labels[5]] }, items.ToArray(), paths[p.Pool]);
    }

    internal async Task RemoveItem(SetupPlan plan, CleanupItem item)
    {
        if (!item.Remove || !plan.Request.Parent.Datacenter.StartsWith(await vc.Instance() + "/", StringComparison.Ordinal))
            throw new SafeError("Cleanup target changed. Review again.");
        var user = plan.Principal;
        switch (item.Kind)
        {
            case "Permission":
                if (!await Assigned(item.Id, user, item.RoleId, item.Name == "TCM-VMs"))
                    throw new SafeError("Permission changed. Review again.");
                if (item.InventoryPath != null) await VerifyPath(item);
                await vc.Run(["permissions.remove", "-i", "-principal", user, item.Id]);
                if ((await Permissions(item.Id)).Any(a => a.Matches(user)))
                    throw new SafeError("Permission removal was not confirmed.");
                break;
            case "Folder":
            case "Pool":
                if ((await Permissions(item.Id)).Length != 0) throw new SafeError("Direct permissions remain. Review again.");
                await VerifyPath(item);
                await CheckContainer(item.Id, item.Parent, item.Name, []);
                await vc.Run(["object.destroy", item.Id]);
                var parent = await vc.Read(item.Parent, item.Kind == "Pool" ? "resourcePool" : "childEntity");
                if (parent.CheckedRefs(item.Kind == "Pool" ? "resourcePool" : "childEntity").Contains(item.Id))
                    throw new SafeError("Removal was not confirmed by the parent object.");
                break;
            case "Role":
                if (!Roles.ContainsKey(item.Name) || !(await CheckRoles()).TryGetValue(item.Name, out var id) ||
                    id != item.RoleId || (await Permissions()).Any(a => a.RoleId == id))
                    throw new SafeError("Role changed or is still assigned. Review again.");
                await vc.Run(["role.remove", item.Name]);
                if ((await CheckRoles()).ContainsKey(item.Name)) throw new SafeError("Role removal was not confirmed.");
                break;
            case "Account":
                await CheckIdentity(user);
                if ((await Permissions()).Any(a => a.Matches(user))) throw new SafeError("The account still has permissions.");
                await vc.Run(["sso.user.rm", plan.Request.Account]);
                if (await Account(plan.Request.Account) != (plan.Domain, false)) throw new SafeError("User removal was not confirmed.");
                break;
            default: throw new SafeError("Unexpected cleanup action.");
        }
    }
}
