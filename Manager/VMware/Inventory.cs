using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Manager;

public sealed partial class Vmware(ITools tools, IDbContextFactory<Store>? stores = null) : IVmware
{
    private const long MiB = 1L << 20, GiB = 1L << 30;

    private static string Datacenter(Placement p, string uuid) =>
        p.Datacenter.StartsWith(uuid + "/Datacenter:", StringComparison.Ordinal)
            ? p.Datacenter[(uuid.Length + 1)..]
            : throw new SafeError("The selected vCenter instance changed. Restore the original connection before continuing.");

    private static SafeError Stale() => new("Placement is incomplete or no longer available. Check the selected vCenter inventory and access.");

    public async Task<Inventory> Discover(Connection c, Placement p, CancellationToken ct)
    {
        // Recovery must remain available to read-only accounts.
        var inventory = await ReadInventory(c, p, ct);
        if (p.Datacenter != "" && await PlacementAccess.Load(stores, p.Datacenter.Split('/')[0], c.Username, ct) is { } access)
            inventory = inventory with { Folders = inventory.Folders.Where(f => access.Folders.Contains(f.Id)).ToArray() };
        return LimitRoot(inventory);
    }

    public async Task<Inventory> DiscoverPlacement(Connection c, Placement p, CancellationToken ct) =>
        LimitRoot(await ReadInventory(c, p, ct, filter: true));

    private static Inventory LimitRoot(Inventory inventory)
    {
        var root = Environment.GetEnvironmentVariable("TALOS_MANAGER_VM_ROOT");
        if (string.IsNullOrEmpty(root)) return inventory;
        return inventory with { Folders = inventory.Folders.Where(f => f.Id == root).ToArray() };
    }

    private async Task<Inventory> ReadInventory(Connection c, Placement p, CancellationToken ct, bool filter = false)
    {
        var vc = new Govc(tools, c, ct);
        var uuid = await vc.Instance();
        var centers = await vc.List("d", "/", "name", "vmFolder");
        var dcs = centers.Select(d => new Resource($"{uuid}/{d.Id}", d.Text("name"))).ToArray();
        if (p.Datacenter == "") return new(dcs, [], [], [], [], []);

        var dc = Datacenter(p, uuid);
        var root = centers.SingleOrDefault(d => d.Id == dc)?.Ref("vmFolder") ?? throw Stale();
        // Folder names are not unique. Keep the full path for display and use only
        // managed object references (never glob-capable paths) for operations.
        var rows = await vc.Run(["find", "-json", "-l", "-I", "/", "-type", "f"]);
        var paths = (JsonSerializer.Deserialize<string[]>(rows) ?? []).Select(row => row.Split('\t', 2))
            .ToDictionary(row => "Folder:" + row[0], row => row[1]);
        if (!paths.TryGetValue(root, out var vmPath)) throw Stale();
        var folders = paths.Where(f => f.Key == root || f.Value.StartsWith(vmPath + "/", StringComparison.Ordinal))
            .Select(f => new Resource(f.Key, f.Value)).ToArray();

        var access = filter ? await PlacementAccess.Load(stores, uuid, c.Username, ct) : null;
        var roles = filter ? await Roles(vc) : [];
        bool Allowed(ManagedObject item, params string[] required) =>
            !filter || required.All(Privileges(item, roles).Contains);
        if (filter)
        {
            var writable = (await vc.List("f", dc, "effectiveRole"))
                .Where(f => Allowed(f, FolderPrivileges) && (access == null || access.Folders.Contains(f.Id)))
                .Select(f => f.Id).ToHashSet();
            folders = folders.Where(f => writable.Contains(f.Id)).ToArray();
        }

        var poolRows = filter || p.Compute != ""
            ? await vc.List("p", dc, "name", "owner", "effectiveRole") : [];
        var usablePools = poolRows.Where(x => x.Id.StartsWith("ResourcePool:") && Allowed(x, PoolImportPrivileges)
            && (access == null || access.Pools.Contains(x.Id))).ToArray();
        var owners = usablePools.Select(x => x.Ref("owner")).ToHashSet();
        var computes = await vc.List("r", dc, "name", "summary.numEffectiveHosts", "datastore", "network", "effectiveRole");
        var usable = computes.Where(x => x.Number("summary.numEffectiveHosts") > 0 && (!filter || owners.Contains(x.Id))).ToArray();
        var choices = usable.Select(x => x.Resource with
        {
            EffectiveHosts = x.Number("summary.numEffectiveHosts"),
            CanEditCluster = filter ? Allowed(x, "Host.Inventory.EditCluster") : null
        }).ToArray();
        if (p.Compute == "") return new(dcs, choices, [], [], [], folders);

        var selected = usable.SingleOrDefault(x => x.Id == p.Compute) ?? throw Stale();
        var pools = usablePools.Where(x => x.Ref("owner") == selected.Id)
            .Select(x => x.Resource with { CanCreatePool = filter ? access == null && Allowed(x, "Resource.CreatePool") : null }).ToArray();
        var datastores = (await vc.List("s", dc, "name", "summary.accessible", "summary.maintenanceMode", "summary.freeSpace", "effectiveRole"))
            .Where(x => selected.Refs("datastore").Contains(x.Id) && x.Text("summary.accessible") == "True" &&
                x.Text("summary.maintenanceMode") is "" or "normal" && Allowed(x, "Datastore.AllocateSpace") &&
                (access == null || access.Stores.Contains(x.Id)))
            .Select(x => new Resource(x.Id, $"{x.Text("name")} ({x.Number("summary.freeSpace") / GiB} GiB free)")
                { FreeGiB = x.Number("summary.freeSpace") / GiB }).ToArray();

        var networks = await vc.List("n", dc, "name", "summary.accessible", "effectiveRole");
        var uplinks = new HashSet<string>();
        if (networks.Any(x => x.Id.StartsWith("DistributedVirtualPortgroup:")))
            foreach (var sw in await vc.List("w", dc, "config.uplinkPortgroup"))
                uplinks.UnionWith(sw.Refs("config.uplinkPortgroup"));
        var ports = networks.Where(x => selected.Refs("network").Contains(x.Id) && x.Text("summary.accessible") == "True" &&
            Allowed(x, "Network.Assign") && (access == null || access.Networks.Contains(x.Id)) &&
            !uplinks.Contains(x.Id) && !x.Text("name").Contains("-DVUplinks-", StringComparison.OrdinalIgnoreCase))
            .Select(x => x.Resource).ToArray();
        return new(dcs, choices, pools, datastores, ports, folders);
    }

    public async Task Preflight(Connection c, Plan plan, Node[] nodes, CancellationToken ct)
    {
        var p = plan.Placement;
        var current = await ReadInventory(c, p, ct);
        if (!current.Pools.Any(x => x.Id == p.Pool) || !current.Datastores.Any(x => x.Id == p.Datastore) ||
            !current.Networks.Any(x => x.Id == p.Network) || !current.Folders.Any(x => x.Id == p.Folder))
            throw Stale();

        var vc = new Govc(tools, c, ct);
        await CheckScope(vc, c, p, plan.Folder?.Id, ct);
        if (plan.NewPool is { Id: null } pool)
        {
            if (await InspectPool(c, p, pool, ct) != null)
                throw new SafeError("A child pool with this name already exists. Choose it directly or enter another name.");
            await Require(vc, await Roles(vc), p.Pool, "Resource.CreatePool");
        }
        if (plan.SeparateControls || plan.Groups?.Any(g => g.SeparateHosts) == true) await CheckDrs(vc, p);
        var pending = new List<Node>();
        var disks = new Dictionary<string, long>();
        foreach (var placement in nodes.Select(plan.ForNode).Distinct())
        {
            if (!current.Pools.Any(r => r.Id == placement.Pool) || !current.Datastores.Any(r => r.Id == placement.Datastore) ||
                !current.Networks.Any(r => r.Id == placement.Network) || !current.Folders.Any(r => r.Id == placement.Folder))
                throw Stale();
            if (placement != p) await CheckScope(vc, c, placement, plan.Folder?.Id, ct);
            await CheckPermissions(vc, placement, placement.Folder == p.Folder && plan.Folder is { Id: null });
        }
        foreach (var node in nodes)
        {
            var location = plan.ForNode(node);
            var needed = plan.DiskSize(node) * GiB;
            if (node.Id == null)
            {
                if (await Find(c, plan, node, ct) != null)
                    throw new SafeError("A VM already exists under a planned name. Inspect vCenter before continuing.");
                pending.Add(node);
            }
            else
            {
                var vm = await Inspect(vc, location, node);
                needed = Math.Max(0, needed - Disk(vm).Bytes);
                if (vm.Text("runtime.powerState") != "poweredOn") pending.Add(node);
            }
            disks[location.Datastore] = disks.GetValueOrDefault(location.Datastore) + needed;
        }
        foreach (var pair in disks)
        {
            var datastore = await vc.Read(pair.Key, "summary.freeSpace");
            if (datastore.Number("summary.freeSpace") < pair.Value)
                throw new SafeError("A selected datastore lacks free space for the remaining virtual disks.");
        }

        if (pending.Count > 0) await CheckCompute(vc, plan, pending);
    }

    private static async Task<Dictionary<int, string?[]>> Roles(Govc vc) =>
        JsonSerializer.Deserialize<JsonElement>(await vc.Run(["role.ls", "-json"])).EnumerateArray()
            .ToDictionary(x => x.GetProperty("roleId").GetInt32(),
                x => x.TryGetProperty("privilege", out var privileges) && privileges.ValueKind == JsonValueKind.Array
                    ? privileges.EnumerateArray().Select(v => v.GetString()).ToArray() : []);

    private static HashSet<string?> Privileges(ManagedObject item, Dictionary<int, string?[]> roles) =>
        item.Items("effectiveRole").SelectMany(r => roles.GetValueOrDefault(r.GetInt32()) ?? []).ToHashSet();

    private static async Task Require(Govc vc, Dictionary<int, string?[]> roles, string id, params string[] required)
    {
        var item = await vc.Read(id, "effectiveRole");
        var granted = Privileges(item, roles);
        var missing = required.Where(r => !granted.Contains(r)).ToArray();
        if (missing.Length > 0)
            throw new SafeError($"Missing privileges on {id}. Check {string.Join(", ", missing)} and propagation.");
    }

    // vCenter checks the import spec against the destination pool before registering a VM.
    internal static readonly string[] PoolImportPrivileges = ["Resource.AssignVMToPool", "VApp.Import",
        "VirtualMachine.Config.AddNewDisk", "VirtualMachine.Config.AdvancedConfig"];

    private static async Task CheckPermissions(Govc vc, Placement p, bool createFolder)
    {
        var roles = await Roles(vc);
        if (createFolder) await Require(vc, roles, p.Folder, "Folder.Create");
        await Require(vc, roles, p.Pool, PoolImportPrivileges);
        await Require(vc, roles, p.Datastore, "Datastore.AllocateSpace");
        await Require(vc, roles, p.Network, "Network.Assign");
        await Require(vc, roles, p.Folder, FolderPrivileges);
    }

    private static readonly string[] FolderPrivileges = ["VApp.Import", "VirtualMachine.Inventory.Create",
            "VirtualMachine.Config.AddNewDisk", "VirtualMachine.Config.AdvancedConfig",
            "VirtualMachine.Config.CPUCount", "VirtualMachine.Config.Memory", "VirtualMachine.Config.DiskExtend",
            "VirtualMachine.Config.Annotation", "VirtualMachine.Interact.PowerOn"];

    private static async Task CheckCompute(Govc vc, Plan plan, List<Node> pending)
    {
        var p = plan.Placement;
        var hosts = await vc.List("h", p.Compute, "runtime.connectionState", "runtime.inMaintenanceMode",
            "runtime.powerState", "datastore", "network", "summary.hardware.numCpuThreads", "summary.hardware.memorySize",
            "summary.quickStats.overallMemoryUsage", "summary.hardware.cpuMhz", "summary.hardware.numCpuCores",
            "summary.quickStats.overallCpuUsage");
        var eligible = hosts.Where(h => h.Text("runtime.connectionState") == "connected" &&
            h.Text("runtime.inMaintenanceMode") == "False" && h.Text("runtime.powerState") == "poweredOn");
        var room = eligible.Where(h => h.Number("summary.hardware.cpuMhz") * h.Number("summary.hardware.numCpuCores") >
            h.Number("summary.quickStats.overallCpuUsage"))
            .ToDictionary(h => h, h => h.Number("summary.hardware.memorySize") - h.Number("summary.quickStats.overallMemoryUsage") * MiB);
        long Memory(Node n) => plan.Ram(n) * GiB;
        var reserved = new Dictionary<string, HashSet<string>>();
        foreach (var node in pending.OrderByDescending(Memory))
        {
            var placement = plan.ForNode(node);
            var group = node.Control ? "control" : "group-" + node.Group;
            if (!reserved.TryGetValue(group, out var taken)) reserved[group] = taken = [];
            var fit = room.Keys.Where(h => room[h] >= Memory(node) && h.Number("summary.hardware.numCpuThreads") >= plan.Cpu(node) &&
                h.Refs("datastore").Contains(placement.Datastore) && h.Refs("network").Contains(placement.Network) && !taken.Contains(h.Id))
                .OrderBy(h => room[h]).FirstOrDefault();
            if (fit == null)
                throw new SafeError("Insufficient host capacity. Check CPU, RAM, host separation and access to datastore and network.");
            room[fit] -= Memory(node);
            if (node.Control ? plan.SeparateControls : plan.Group(node)?.SeparateHosts == true) taken.Add(fit.Id);
        }
        foreach (var group in pending.GroupBy(n => plan.ForNode(n).Pool))
        {
            var pool = await vc.Read(group.Key, "runtime.memory.maxUsage", "runtime.memory.overallUsage", "runtime.cpu.maxUsage");
            if (pool.Number("runtime.memory.maxUsage") - pool.Number("runtime.memory.overallUsage") < group.Sum(Memory) ||
                pool.Number("runtime.cpu.maxUsage") <= 0)
                throw new SafeError("A resource pool lacks CPU or memory headroom. Check pool limits and usage.");
        }
    }
}
