using System.Text.Json;
using System.Text.RegularExpressions;

namespace Manager;

internal sealed record SetupTemplate(string Folder, string PoolPrefix, string[] Environments, bool CreatePools)
{
    public static SetupTemplate Default => new("Talos Managed", "Talos", ["Development", "Test", "Production"], true);

    public void Validate()
    {
        static bool Valid(string name) => Regex.IsMatch(name, @"\A[A-Za-z0-9][A-Za-z0-9 ._-]{0,47}\z") && name == name.Trim();
        if (!Valid(Folder) || !Valid(PoolPrefix) || Environments.Length is < 1 or > 8 ||
            Environments.Any(x => !Valid(x) || PoolName(x).Length > 80) ||
            Environments.Distinct(StringComparer.OrdinalIgnoreCase).Count() != Environments.Length)
            throw new SafeError("Use 1–8 distinct environments and simple names up to 48 characters. Start with a letter or digit. Pool names must fit 80 characters.");
    }

    public string PoolName(string environment) => PoolPrefix + "-" + environment;
}

internal sealed record SetupRequest(Placement Parent, SetupTemplate Template, string Account, bool Resume);
internal sealed record SetupTarget(string Name, string? Folder, string? Pool);
internal sealed record SetupPlan(SetupRequest Request, string Principal, string Domain, string? Root, SetupTarget[] Targets,
    string[] Browse, string[] NewRoles, string[] Labels, bool RootFolder, bool RootPool);

internal sealed partial class VCenterSetup(ITools tools, Connection privileged, CancellationToken ct)
{
    private readonly Govc vc = new(tools, privileged, ct);
    private readonly Vmware vm = new(tools);

    internal static readonly Dictionary<string, string[]> Roles = new()
    {
        ["TCM-VMs"] = ["Folder.Create", "VApp.Import", "VirtualMachine.Config.AddNewDisk",
            "VirtualMachine.Inventory.Create", "VirtualMachine.Inventory.Delete", "VirtualMachine.Interact.PowerOn",
            "VirtualMachine.Interact.PowerOff", "VirtualMachine.Config.CPUCount", "VirtualMachine.Config.Memory",
            "VirtualMachine.Config.DiskExtend", "VirtualMachine.Config.Annotation", "VirtualMachine.Config.AdvancedConfig"],
        ["TCM-Compute"] = Vmware.PoolImportPrivileges,
        ["TCM-Storage"] = ["Datastore.AllocateSpace"],
        ["TCM-Network"] = ["Network.Assign"]
    };

    private async Task<Dictionary<string, int>> CheckRoles()
    {
        var roles = JsonSerializer.Deserialize<JsonElement>(await vc.Run(["role.ls", "-json"]));
        var ids = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var role in roles.EnumerateArray())
        {
            var name = role.GetProperty("name").GetString()!;
            if (name != "ReadOnly" && !Roles.Keys.Contains(name, StringComparer.OrdinalIgnoreCase)) continue;
            var id = role.GetProperty("roleId").GetInt32();
            if (name == "ReadOnly")
            {
                if (id != -2) throw new SafeError("The built-in ReadOnly role could not be identified.");
            }
            else
            {
                var actual = role.GetProperty("privilege").EnumerateArray().Select(x => x.GetString()!)
                    .Except(["System.Read", "System.View", "System.Anonymous"]).ToHashSet();
                if (name == "TCM-Compute" && actual.IsProperSubsetOf(Vmware.PoolImportPrivileges))
                {
                    var missing = string.Join(", ", Vmware.PoolImportPrivileges.Except(actual));
                    throw new SafeError($"TCM-Compute is missing {missing}. In vSphere, review all assignments before editing this role. Limit it to the intended resource pools. No role was changed.");
                }
                if (!Roles.TryGetValue(name, out var required) || !actual.SetEquals(required))
                    throw new SafeError($"Role {name} already exists with a different definition. Review it in vCenter. No role will be overwritten.");
            }
            ids.Add(name, id);
        }
        if (!ids.ContainsKey("ReadOnly")) throw new SafeError("The built-in ReadOnly role must be visible.");
        return ids;
    }

    private static void ValidateAccount(string name)
    {
        if (!Regex.IsMatch(name, @"\Asvc-[a-z0-9][a-z0-9_-]{1,43}\z"))
            throw new SafeError("Enter a dedicated local SSO name starting with svc- and lowercase letters, digits, underscores or hyphens.");
    }

    private async Task<(string Domain, bool Exists)> Account(string name)
    {
        ValidateAccount(name);
        var users = JsonSerializer.Deserialize<JsonElement>(await vc.Run(["sso.user.ls", "-json"]));
        var ids = users.EnumerateArray().Select(x => x.GetProperty("Id")).ToArray();
        var domains = ids.Select(x => x.GetProperty("Domain").GetString()!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (domains.Length != 1 || !Regex.IsMatch(domains[0], @"\A[a-zA-Z0-9][a-zA-Z0-9.-]{0,252}\z"))
            throw new SafeError("Could not establish the local SSO domain. Use a local SSO administrator.");
        var match = ids.SingleOrDefault(x => string.Equals(x.GetProperty("Name").GetString(), name, StringComparison.OrdinalIgnoreCase));
        return (domains[0], match.ValueKind != JsonValueKind.Undefined);
    }

    private async Task CheckIdentity(string principal)
    {
        var identity = JsonSerializer.Deserialize<JsonElement>(await vc.Run(["sso.user.id", "-json", principal]));
        var user = identity.GetProperty("User");
        var id = user.GetProperty("Id");
        var upn = id.GetProperty("Name").GetString() + "@" + id.GetProperty("Domain").GetString();
        if (!upn.Equals(principal, StringComparison.OrdinalIgnoreCase) || user.GetProperty("Kind").GetString() != "person")
            throw new SafeError("The account is not the expected local SSO user.");
        if (identity.TryGetProperty("Group", out var groups) && groups.ValueKind == JsonValueKind.Array &&
            groups.EnumerateArray().Any(g => g.GetProperty("Name").GetString()?.ToLowerInvariant() is not ("users" or "everyone")))
            throw new SafeError("The service account has additional SSO group memberships. Review its rights before handing it over.");
    }

    public async Task<SetupPlan> Review(SetupRequest request, bool cleanup = false)
    {
        request.Template.Validate();
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TALOS_MANAGER_VM_ROOT")))
            throw new SafeError("An existing VM root restriction is configured. Use manual setup within the restricted parent.");
        if (privileged.Username.Split('\\').Last().Split('@')[0].Equals(request.Account, StringComparison.OrdinalIgnoreCase))
            throw new SafeError("The temporary login is the service account. Return to Sign in and use a separate vCenter SSO administrator.");
        var (domain, exists) = await Account(request.Account);
        var principal = request.Account + "@" + domain;
        if (!cleanup && exists != request.Resume) throw new SafeError(exists
            ? "That account already exists. Choose another name or explicitly finish a previous setup using the existing service password."
            : "The local service account was not found. Clear the resume option to create it.");
        if (exists) await CheckIdentity(principal);
        var plan = await InspectLayout(request with { Resume = exists }, domain, cleanup ? LayoutCheck.Cleanup : LayoutCheck.Prepare);
        var roles = await CheckRoles();
        if (exists && !cleanup)
        {
            var p = request.Parent;
            foreach (var id in plan.Browse) await Assigned(id, principal, roles["ReadOnly"], false);
            if (plan.Root != null) await Assigned(plan.Root, principal, roles["ReadOnly"], false);
            foreach (var target in plan.Targets)
            {
                if (target.Folder != null) await Assigned(target.Folder, principal, roles.GetValueOrDefault("TCM-VMs", int.MinValue), true);
                if (target.Pool != null) await Assigned(target.Pool, principal, roles.GetValueOrDefault("TCM-Compute", int.MinValue), false);
            }
            await Assigned(p.Datastore, principal, roles.GetValueOrDefault("TCM-Storage", int.MinValue), false);
            await Assigned(p.Network, principal, roles.GetValueOrDefault("TCM-Network", int.MinValue), false);
        }
        return plan with { NewRoles = Roles.Keys.Where(x => !roles.ContainsKey(x)).ToArray() };
    }

    // Inventory-only reviews cannot issue an Apply ticket. SSO and role checks run independently on the administrator's machine.
    private static void ValidateReadOnlyRequest(SetupRequest request, string domain)
    {
        ValidateAccount(request.Account);
        request.Template.Validate();
        if (!Regex.IsMatch(domain, @"\A[a-zA-Z0-9][a-zA-Z0-9.-]{0,252}\z") ||
            domain.Split('.').Any(label => label.Length is < 1 or > 63 || label.StartsWith('-') || label.EndsWith('-')))
            throw new SafeError("Enter the local vCenter SSO domain, for example sso.example.invalid.");
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TALOS_MANAGER_VM_ROOT")))
            throw new SafeError("An existing VM root restriction is configured. Use manual setup within the restricted parent.");
    }

    internal Task<SetupPlan> ExportLayout(SetupRequest request, string domain)
    {
        ValidateReadOnlyRequest(request, domain);
        return InspectLayout(request, domain, LayoutCheck.Prepare);
    }

    private enum LayoutCheck { Prepare, Cleanup, Verify }

    private async Task<SetupPlan> InspectLayout(SetupRequest request, string domain, LayoutCheck check)
    {
        var cleanup = check == LayoutCheck.Cleanup;
        var preparing = check == LayoutCheck.Prepare;
        var p = request.Parent;
        var template = request.Template;
        var current = await vm.Discover(privileged, p, ct);
        static string Label(Resource[] items, string id) => items.SingleOrDefault(i => i.Id == id)?.Name ??
            throw new SafeError("Select a visible resource in each field and reload inventory if needed.");
        string[] labels = [Label(current.Datacenters, p.Datacenter), Label(current.Computes, p.Compute), Label(current.Folders, p.Folder),
            Label(current.Pools, p.Pool), Label(current.Datastores, p.Datastore), Label(current.Networks, p.Network)];
        var dc = p.Datacenter.Split('/').Last();
        var compute = await vc.Read(p.Compute, "resourcePool", "host");
        if (preparing && template.CreatePools && p.Compute.StartsWith("ClusterComputeResource:", StringComparison.Ordinal) &&
            !(await vc.Read(p.Compute, "configurationEx")).DrsEnabled())
            throw new SafeError("Child pools require DRS on a compute cluster. Clear Create resource pools to use the selected pool.");
        var folders = await vc.List("f", dc, "name", "parent", "childEntity");
        var pools = template.CreatePools ? await vc.List("p", cleanup ? dc : p.Compute, "name", "parent", "resourcePool", "vm", "owner") : [];
        static ManagedObject? Child(ManagedObject[] items, string? parent, string name)
        {
            if (parent == null) return null;
            var found = items.Where(x => x.Ref("parent") == parent && x.Text("name").Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (found.Length > 1 || found.Length == 1 && found[0].Text("name") != name)
                throw new SafeError("A similar name already exists. Choose a unique name.");
            return found.SingleOrDefault();
        }
        var root = Child(folders, p.Folder, template.Folder);
        if (cleanup)
        {
            static void CheckParent(ManagedObject[] items, Resource[] choices, string selected, string child, string field)
            {
                var matches = items.Where(i => i.Text("name") == child).Select(i => i.Ref("parent")).Distinct().ToArray();
                if (matches.Length != 1 || matches[0] == selected) return;
                var parent = choices.SingleOrDefault(c => c.Id == matches[0]);
                if (parent != null)
                    throw new SafeError($"“{child}” is under a different parent. Go back to Placement and verify {field} “{parent.Name}” ({parent.Id}).");
            }
            var (owner, _) = PoolLayout(pools, template);
            if (owner != "" && owner != p.Compute && current.Computes.FirstOrDefault(c => c.Id == owner) is { } actual)
                throw new SafeError($"The environment pools belong to “{actual.Name}” ({owner}). Go back to Placement and select that compute resource.");
            CheckParent(folders, current.Folders, p.Folder, template.Folder, "Parent VM folder");
            if (template.CreatePools)
                foreach (var environment in template.Environments)
                    CheckParent(pools, current.Pools, p.Pool, template.PoolName(environment), "Parent resource pool");
        }
        var targets = new List<SetupTarget>();
        foreach (var env in template.Environments)
        {
            var folder = Child(folders, root?.Id, env);
            var pool = template.CreatePools ? Child(pools, p.Pool, template.PoolName(env)) : null;
            if (pool != null && (pool.Ref("owner") != p.Compute || !pool.Id.StartsWith("ResourcePool:")) ||
                preparing && (folder?.Items("childEntity").Any() == true || pool?.Items("vm").Any() == true ||
                    pool?.Items("resourcePool").Any() == true))
                throw new SafeError($"The target for {env} is occupied or incompatible. Choose an empty target.");
            targets.Add(new(env, folder?.Id, template.CreatePools ? pool?.Id : p.Pool));
        }
        if (check != LayoutCheck.Verify && root != null && root.Refs("childEntity").Any(id => !targets.Any(t => t.Folder == id)))
            throw new SafeError("The managed root contains unrelated objects. Use a new dedicated root.");
        var browse = new HashSet<string> { dc, p.Compute };
        // SetEntityPermissions rejects direct grants on standalone hosts and root pools.
        if (p.Compute.StartsWith("ClusterComputeResource:", StringComparison.Ordinal))
            foreach (var host in compute.Refs("host")) browse.Add(host);
        if (preparing && !template.CreatePools && compute.Ref("resourcePool") == p.Pool)
            throw new SafeError("vCenter does not allow direct grants on the root resource pool. Select a child pool or enable Create resource pools.");
        var center = await vc.Read(dc, "vmFolder");
        if (p.Folder != center.Ref("vmFolder")) browse.Add(p.Folder);
        if (template.CreatePools && compute.Ref("resourcePool") != p.Pool) browse.Add(p.Pool);
        if (p.Network.StartsWith("DistributedVirtualPortgroup:"))
        {
            var sw = (await vc.Read(p.Network, "config.distributedVirtualSwitch")).Ref("config.distributedVirtualSwitch");
            if (sw != "") browse.Add(sw);
        }
        return new(request, request.Account + "@" + domain, domain, root?.Id, targets.ToArray(), browse.Order().ToArray(),
            [], labels, p.Folder == center.Ref("vmFolder"), p.Pool == compute.Ref("resourcePool"));
    }
}
