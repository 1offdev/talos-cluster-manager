using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Manager;

public record DiscoveredCluster(string Key, Plan Plan, Node[] Nodes, string? Warning = null,
    int? OriginalCount = null, string? FolderPath = null, string[]? ControlAddresses = null);

public interface INodeInventory
{
    Task<DiscoveredCluster[]> DiscoverClusters(Connection c, Placement scope, CancellationToken ct);
    Task<Node[]> ReadNodes(Connection c, Plan plan, Node[] nodes, CancellationToken ct);
}

public sealed partial class Vmware : INodeInventory
{
    // Do not request config.extraConfig. Recovery never needs the machine configuration.
    private static readonly string[] ObservationFields = [
        "name", "config.annotation", "resourcePool", "network", "datastore", "parent",
        "config.hardware.device", "config.hardware.memoryMB", "config.hardware.numCPU",
        "config.template", "runtime.powerState", "runtime.connectionState", "guest.ipAddress", "guest.net"
    ];

    private static Node Observe(ManagedObject vm, Node expected, Placement placement, string vip, List<string>? candidates = null)
    {
        if (expected.Id != vm.Id || expected.Name != vm.Text("name") || vm.Text("config.annotation") != Marker(expected) ||
            vm.Text("config.template") != "False" || vm.Text("runtime.connectionState") != "connected" ||
            vm.Ref("parent") != placement.Folder || vm.Ref("resourcePool") != placement.Pool ||
            !vm.Refs("network").SequenceEqual([placement.Network]) ||
            !vm.Refs("datastore").SequenceEqual([placement.Datastore]))
            throw new SafeError($"Cannot verify VM identity and placement for {expected.Name}. Check vCenter.");

        var disk = DiskIdentity(vm);
        if (expected.DiskIdentity != null && expected.DiskIdentity != disk)
            throw new SafeError($"Disk identity changed on {expected.Name}. Verify the original VM disk in vCenter.");

        var macs = vm.Items("config.hardware.device").Where(d => d.TryGetProperty("macAddress", out _))
            .Select(d => d.GetProperty("macAddress").GetString()?.ToLowerInvariant()).ToArray();
        if (macs.Length != 1 || macs[0] is not string mac || !Regex.IsMatch(mac, @"\A(?:[a-f0-9]{2}:){5}[a-f0-9]{2}\z"))
            throw new SafeError($"Cannot verify a single VM network adapter for {expected.Name}.");

        // Restrict guest addresses to the hardware adapter. A CNI bridge or the
        // virtual IP of the elected leader must never replace a DHCP address.
        var interfaces = vm.Items("guest.net").ToArray();
        var ips = interfaces.Where(n => n.TryGetProperty("macAddress", out var value) &&
                string.Equals(value.GetString(), mac, StringComparison.OrdinalIgnoreCase))
            .Where(n => n.TryGetProperty("ipAddress", out var values) && values.ValueKind == JsonValueKind.Array)
            .SelectMany(n => n.GetProperty("ipAddress").EnumerateArray().Select(ip => ip.GetString())).ToList();
        if (interfaces.Length == 0) ips.Add(vm.Text("guest.ipAddress"));
        var addresses = ips.Where(ip => ip != vip && IPAddress.TryParse(ip, out var parsed) && parsed.ToString() == ip &&
            parsed.GetAddressBytes() is [> 0 and < 224 and not 127, _, _, _] && !ip.StartsWith("169.254.")).Distinct().ToArray();
        var ip = vm.Text("runtime.powerState") == "poweredOn" && addresses.Length == 1 ? addresses[0] : null;
        if (expected.Control && vm.Text("runtime.powerState") == "poweredOn" && addresses.Length == 2)
            candidates?.AddRange(addresses.OfType<string>());
        return expected with { Ip = ip, Mac = mac, DiskIdentity = disk };
    }

    public async Task<Node[]> ReadNodes(Connection c, Plan plan, Node[] nodes, CancellationToken ct)
    {
        VerifyParent(plan.Placement);
        var vc = new Govc(tools, c, ct);
        Datacenter(plan.Placement, await vc.Instance());
        var result = new List<Node>();
        foreach (var node in nodes)
        {
            if (node.Id == null || !node.Id.StartsWith("VirtualMachine:") || node.Removed || node.Removing)
                throw new SafeError("Cannot refresh nodes without active VM references.");
            var vm = await vc.Read(node.Id, ObservationFields);
            result.Add(Observe(vm, node, plan.Target().ForNode(node), plan.Vip));
        }
        return result.ToArray();
    }

    private static readonly Regex ManagedName = new(
        @"\A(?<name>[a-z][a-z0-9-]{1,30}[a-z0-9])-(?<suffix>[a-f0-9]{8})-(?:n(?<count>[1-9][0-9]?)-)?(?:(?<group>[a-z][a-z0-9-]{0,14})-)?(?<role>cp[123]|w[1-9][0-9]?)\z",
        RegexOptions.NonBacktracking);

    public async Task<DiscoveredCluster[]> DiscoverClusters(Connection c, Placement scope, CancellationToken ct)
    {
        VerifyParent(scope);
        var vc = new Govc(tools, c, ct);
        var dc = Datacenter(scope, await vc.Instance());
        var selected = new Placement(Datacenter: scope.Datacenter, Folder: scope.Folder);
        var inventory = await Discover(c, selected, ct);
        if (!inventory.Folders.Any(f => f.Id == selected.Folder)) throw Stale();

        // Follow managed object references, never path prefixes. The selected folder
        // may be above several environments, each containing its own cluster folders.
        var all = await vc.List("f", dc, "name", "parent", "childEntity");
        var root = all.SingleOrDefault(f => f.Id == selected.Folder) ?? throw Stale();
        var children = all.ToLookup(f => f.Ref("parent"));
        var folders = new Dictionary<string, ManagedObject>();
        var paths = new Dictionary<string, string> { [root.Id] = inventory.Folders.Single(f => f.Id == root.Id).Name };
        var pending = new Queue<ManagedObject>();
        pending.Enqueue(root);
        while (pending.TryDequeue(out var parent))
        {
            ct.ThrowIfCancellationRequested();
            if (!folders.TryAdd(parent.Id, parent)) throw Stale();
            foreach (var child in children[parent.Id])
            {
                paths[child.Id] = paths[parent.Id] + "/" + child.Text("name");
                pending.Enqueue(child);
            }
        }
        // Avoid a govc container view on an empty folder, which waits for changes.
        var visible = folders.Values.SelectMany(f => f.Refs("childEntity"))
            .Where(id => id.StartsWith("VirtualMachine:")).ToHashSet();
        if (visible.Count == 0) return [];
        var members = (await vc.List("m", selected.Folder, "name", "config.annotation", "parent"))
            .Where(v => visible.Contains(v.Id) && folders.ContainsKey(v.Ref("parent")))
            .Select(v => (Vm: v, Match: ManagedName.Match(v.Text("name"))))
            .Where(x => x.Match.Success && x.Vm.Text("config.annotation") == Marker(new Node(x.Match.Value, false)))
            .GroupBy(x => x.Match.Groups["name"].Value + "-" + x.Match.Groups["suffix"].Value)
            .OrderBy(g => g.Key).ToArray();
        if (members.Length > 40) throw new SafeError("Too many clusters in this scope. Select a narrower VM folder.");

        var result = new List<DiscoveredCluster>();
        foreach (var group in members)
        {
            var first = group.OrderByDescending(x => x.Match.Groups["role"].Value.StartsWith("cp")).ThenBy(x => x.Match.Value).First();
            var folder = folders[first.Vm.Ref("parent")];
            var plan = new Plan(first.Match.Groups["name"].Value, "", selected,
                Folder: new ClusterFolder(folder.Text("name"), folder.Id, true), Imported: true);
            var nodes = group.OrderByDescending(x => x.Match.Groups["role"].Value.StartsWith("cp")).ThenBy(x => x.Match.Value)
                .Select(x => new Node(x.Match.Value, x.Match.Groups["role"].Value.StartsWith("cp"), x.Vm.Id, Group: x.Match.Groups["group"].Success ? x.Match.Groups["group"].Value : null)).ToArray();
            try
            {
                if (nodes.Length > 25) throw new SafeError("More than 25 machines share this cluster identity. Check for duplicate VMs.");
                if (nodes.Select(n => n.Name).Distinct().Count() != nodes.Length)
                    throw new SafeError("Duplicate machine names. Verify original VMs in vCenter.");
                var candidates = new List<string>();
                var machines = new List<ManagedObject>();
                var placements = new Dictionary<string, Placement>();
                for (var i = 0; i < nodes.Length; i++)
                {
                    var vm = await vc.Read(nodes[i].Id!, ObservationFields);
                    if (i == 0)
                    {
                        var pool = vm.Ref("resourcePool");
                        if (!pool.StartsWith("ResourcePool:")) throw Stale();
                        var owner = (await vc.Read(pool, "owner")).Ref("owner");
                        if (!inventory.Computes.Any(x => x.Id == owner)) throw Stale();
                        var placement = selected with
                        {
                            Compute = owner,
                            Pool = pool,
                            Network = vm.Refs("network").FirstOrDefault() ?? throw Stale(),
                            Datastore = vm.Refs("datastore").FirstOrDefault() ?? throw Stale()
                        };
                        plan = plan with { Placement = placement };
                    }
                    var actual = plan.Target().Placement;
                    if (nodes[i].Group is string label)
                    {
                        if (!placements.TryGetValue(label, out actual!))
                        {
                            var resource = vm.Ref("resourcePool");
                            if (!resource.StartsWith("ResourcePool:") || (await vc.Read(resource, "owner")).Ref("owner") != plan.Placement.Compute)
                                throw Stale();
                            actual = plan.Placement with
                            {
                                Pool = resource,
                                Folder = vm.Ref("parent"),
                                Network = vm.Refs("network").FirstOrDefault() ?? throw Stale(),
                                Datastore = vm.Refs("datastore").FirstOrDefault() ?? throw Stale()
                            };
                            placements[label] = actual;
                        }
                    }
                    await CheckScope(vc, c, actual, plan.Folder?.Id, ct);
                    nodes[i] = Observe(vm, nodes[i], actual, "", candidates);
                    machines.Add(vm);
                }
                // Scaling preserves the initial n<count> prefix. Only the original
                // standard layout omits it. Worker numbers can have gaps after removal.
                var marker = first.Match.Groups["count"];
                var original = marker.Success ? int.Parse(marker.Value) : 5;
                var controls = group.Where(x => x.Match.Groups["role"].Value.StartsWith("cp"))
                    .Select(x => x.Match.Groups["role"].Value).Order().ToArray();
                if (original > 25 || original < controls.Length ||
                    !(controls.SequenceEqual(["cp1", "cp2", "cp3"]) || marker.Success && controls.SequenceEqual(["cp1"])) ||
                    nodes.Any(n => n.Control && n.Group != null) || group.Any(x => x.Match.Groups["count"].Value != marker.Value))
                    throw new SafeError("Incomplete group. Verify the original control planes and matching VM name prefixes. Search a common parent folder.");
                plan = MeasuredPlan(plan, machines, nodes, placements);
                if (nodes.Where(n => n.Ip != null).GroupBy(n => n.Ip).Any(g => g.Count() > 1) ||
                    nodes.Select(n => n.Mac).Distinct().Count() != nodes.Length)
                    throw new SafeError("Verify power, DHCP and unique guest IPs and MAC addresses before importing.");
                result.Add(new(group.Key, plan, nodes, OriginalCount: original, FolderPath: paths[folder.Id], ControlAddresses: candidates.ToArray()));
            }
            catch (SafeError error)
            {
                result.Add(new(group.Key, plan, nodes, error.Message, FolderPath: paths[folder.Id]));
            }
        }
        return result.ToArray();
    }

    private static Plan MeasuredPlan(Plan plan, List<ManagedObject> machines, Node[] nodes, Dictionary<string, Placement> placements)
    {
        static int Uniform(IEnumerable<long> values, long units)
        {
            var distinct = values.Distinct().ToArray();
            if (distinct.Length != 1 || distinct[0] <= 0 || distinct[0] % units != 0)
                throw new SafeError("Check VM sizes. Hardware must be consistent within each role and disk sizes must match.");
            return checked((int)(distinct[0] / units));
        }
        var cp = machines.Where((m, i) => nodes[i].Control).ToArray();
        var workers = machines.Where((m, i) => !nodes[i].Control && nodes[i].Group == null).ToArray();
        int Cpu(ManagedObject[] set) => Uniform(set.Select(m => m.Number("config.hardware.numCPU")), 1);
        int Ram(ManagedObject[] set) => Uniform(set.Select(m => m.Number("config.hardware.memoryMB")), 1024);
        var groups = placements.Select(pair =>
        {
            var members = machines.Where((m, i) => nodes[i].Group == pair.Key).ToArray();
            var p = pair.Value;
            return new WorkerGroup(pair.Key, members.Length, Cpu(members), Ram(members),
                Uniform(members.Select(m => Disk(m).Bytes), GiB), Pool: p.Pool, Datastore: p.Datastore, Network: p.Network, Folder: p.Folder);
        }).ToArray();
        return plan with
        {
            ControlCount = cp.Length,
            WorkerCount = workers.Length,
            Groups = groups.Length == 0 ? null : groups,
            ControlCpu = Cpu(cp),
            ControlRam = Ram(cp),
            WorkerCpu = workers.Length == 0 ? 0 : Cpu(workers),
            WorkerRam = workers.Length == 0 ? 0 : Ram(workers),
            Disk = Uniform(cp.Concat(workers).Select(m => Disk(m).Bytes), GiB)
        };
    }
}
