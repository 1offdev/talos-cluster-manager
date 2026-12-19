using System.Text.Json;

namespace Manager;

internal sealed partial class VCenterSetup
{
    private async Task<bool> Assigned(string target, string principal, int roleId, bool propagate)
    {
        var json = JsonSerializer.Deserialize<JsonElement>(await vc.Run(["permissions.ls", "-i", "-a=false", "-json", target]));
        if (!json.TryGetProperty("Permissions", out var permissions) || permissions.ValueKind == JsonValueKind.Null) return false;
        var parts = principal.Split('@');
        foreach (var permission in permissions.EnumerateArray())
        {
            var name = permission.GetProperty("principal").GetString();
            if (permission.GetProperty("group").GetBoolean() ||
                !string.Equals(principal, name, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(parts[1] + "\\" + parts[0], name, StringComparison.OrdinalIgnoreCase)) continue;
            if (permission.GetProperty("roleId").GetInt32() != roleId || permission.GetProperty("propagate").GetBoolean() != propagate)
                throw new SafeError("A conflicting direct permission already exists. Review it in vCenter. No permission was replaced.");
            return true;
        }
        return false;
    }

    public async Task<EnvironmentProfile[]> Apply(SetupPlan plan, string password, Func<string, Task> checkpoint, Func<string, bool, Task>? remember = null)
    {
        Task Record(string key, bool created) => remember?.Invoke(key, created) ?? Task.CompletedTask;
        var request = plan.Request;
        var parent = request.Parent;
        var template = request.Template;
        if (password.Length is < 16 or > 127 || password.Any(char.IsControl) || password == privileged.Password)
            throw new SafeError("Use a separate service password of 16–127 characters that meets vCenter policy.");
        var service = privileged with { Username = plan.Principal, Password = password };
        if (!request.Resume)
        {
            await checkpoint("Create local SSO account");
            await LocalServiceAccount.Create(vc, privileged, plan.Domain, request.Account, password, ct);
            if (await Account(request.Account) != (plan.Domain, true))
                throw new SafeError("Could not confirm account creation. Inspect local SSO users before retrying.");
            await CheckIdentity(plan.Principal);
        }
        await Record("account", !request.Resume);
        await checkpoint("Verify service account login");
        var limited = new Govc(tools, service, ct);
        // A new SSO user may not have any vCenter inventory access yet.
        if (string.IsNullOrWhiteSpace(await limited.Run(["session.login", "-issue"])))
            throw new SafeError("SSO did not verify the supplied service password.");

        foreach (var role in plan.NewRoles)
        {
            await checkpoint($"Create role {role}");
            await vc.Run(["role.create", role, .. Roles[role]]);
            await Record($"role:{role}:{(await CheckRoles())[role]}", true);
        }
        var roles = await CheckRoles();
        foreach (var name in Roles.Keys.Except(plan.NewRoles))
            await Record($"role:{name}:{roles[name]}", false);
        async Task Grant(string target, string role, bool propagate = false)
        {
            var key = $"grant:{target}:{roles[role]}";
            if (await Assigned(target, plan.Principal, roles[role], propagate))
            {
                await Record(key, false);
                return;
            }
            await checkpoint($"Assign {role} on {target}");
            await vc.Run(["permissions.set", "-i", "-principal", plan.Principal, "-role", role,
                "-propagate=" + (propagate ? "true" : "false"), target]);
            if (!await Assigned(target, plan.Principal, roles[role], propagate))
                throw new SafeError($"Verify the {role} permission on {target} in vCenter before continuing.");
            await Record(key, true);
        }

        async Task<string> Folder(Placement p, string name, string? expected)
        {
            var folder = await vm.Folder(privileged, p, name, ct);
            if (folder.Id != expected) throw new SafeError("A folder changed after review. Inspect the current layout.");
            if (folder.Id != null)
            {
                await Record(folder.Id, false);
                return folder.Id;
            }
            await checkpoint("Create VM folder " + name);
            await vm.CreateFolder(privileged, p, name, ct);
            var created = (await vm.Folder(privileged, p, name, ct)).Id ?? throw new SafeError("Folder creation was not confirmed.");
            await Record(created, true);
            return created;
        }

        var root = await Folder(parent, template.Folder, plan.Root);
        var profiles = new List<EnvironmentProfile>();
        foreach (var target in plan.Targets)
        {
            var folder = await Folder(parent with { Folder = root }, target.Name, target.Folder);
            var pool = parent.Pool;
            if (template.CreatePools)
            {
                var child = new PoolRequest(template.PoolName(target.Name), parent.Pool);
                if (await vm.InspectPool(privileged, parent, child, ct) != target.Pool)
                    throw new SafeError("A pool changed after review. Inspect the current layout.");
                if (target.Pool == null)
                {
                    await checkpoint("Create resource pool " + child.Name);
                    await vm.CreatePool(privileged, parent, child, ct);
                }
                pool = await vm.InspectPool(privileged, parent, child, ct) ?? throw new SafeError("Pool creation was not confirmed.");
                await Record(pool, target.Pool == null);
            }
            profiles.Add(new(target.Name, parent with { Folder = folder, Pool = pool }, 2, 4, 4, 8, 50));
        }
        foreach (var id in plan.Browse.Append(root)) await Grant(id, "ReadOnly");
        await Grant(parent.Datastore, "TCM-Storage");
        await Grant(parent.Network, "TCM-Network");
        foreach (var pool in profiles.Select(x => x.Placement.Pool).Distinct()) await Grant(pool, "TCM-Compute");
        foreach (var profile in profiles)
        {
            var folder = await vc.Read(profile.Placement.Folder, "parent", "name", "childEntity");
            if (folder.Ref("parent") != root || folder.Text("name") != profile.Name || folder.Items("childEntity").Any())
                throw new SafeError("Folder is no longer empty or its placement changed. VM access was not granted.");
            await Grant(folder.Id, "TCM-VMs", true);
        }
        await checkpoint("Verify limited account inventory and placement privileges");
        var inventory = await vm.Discover(service, parent, ct);
        foreach (var profile in profiles)
        {
            profile.Validate(inventory);
            await Vmware.VerifySetupPrivileges(limited, profile.Placement);
        }
        return profiles.ToArray();
    }
}

public sealed partial class Vmware
{
    internal static async Task VerifySetupPrivileges(Govc vc, Placement placement)
    {
        await CheckPermissions(vc, placement, true);
        await Require(vc, await Roles(vc), placement.Folder, "VirtualMachine.Inventory.Delete", "VirtualMachine.Interact.PowerOff");
    }
}
