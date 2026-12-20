using System.Net;
using System.Text;
using System.Text.Json;

namespace Manager;

public sealed partial class Vmware
{
    // govc sets Annotation on the import spec itself, before the VM is registered.
    // The node name includes the random suffix persisted with deployment intent.
    private static string Marker(Node node) => "Talos Cluster Manager / " + node.Name;

    private static async Task<ManagedObject> Inspect(Govc vc, Placement p, Node node, bool requireIdle = true)
    {
        if (node.Id == null || !node.Id.StartsWith("VirtualMachine:", StringComparison.Ordinal))
            throw new SafeError("VM reference missing. Verify the original VM in vCenter.");
        if (requireIdle) await vc.WaitForIdle(node.Id, node.Name, TimeSpan.FromMinutes(5));
        var vm = await vc.Read(node.Id, "name", "config.annotation", "runtime.connectionState",
            "resourcePool", "network", "datastore", "parent", "runtime.powerState", "config.hardware.device",
            "config.hardware.memoryMB", "config.hardware.numCPU", "config.extraConfig", "config.template");
        if (vm.Text("name") != node.Name || vm.Text("config.annotation") != Marker(node) ||
            vm.Ref("parent") != p.Folder || vm.Ref("resourcePool") != p.Pool ||
            !vm.Refs("network").SequenceEqual([p.Network]) || !vm.Refs("datastore").Contains(p.Datastore) ||
            vm.Text("config.template") != "False" || vm.Text("runtime.connectionState") != "connected")
            throw new SafeError($"Verify ownership, placement and import completion of {node.Name} in vCenter before retrying.");

        if (node.DiskIdentity != null && node.DiskIdentity != DiskIdentity(vm))
            throw new SafeError($"Disk identity changed on {node.Name}. Verify the original VM disk in vCenter.");
        return vm;
    }

    private static string DiskIdentity(ManagedObject vm)
    {
        var disk = Disk(vm);
        var device = vm.Items("config.hardware.device").Single(d => d.GetProperty("key").GetInt32() == disk.Key);
        if (device.TryGetProperty("backing", out var backing))
        {
            foreach (var field in new[] { "uuid", "fileName" })
                if (backing.TryGetProperty(field, out var value) && !string.IsNullOrWhiteSpace(value.GetString()))
                    return field + "=" + value.GetString();
        }
        throw new SafeError("Cannot identify the VM disk. Verify the virtual disk backing and inventory access.");
    }

    private static (int Key, long Bytes) Disk(ManagedObject vm)
    {
        var disks = vm.Items("config.hardware.device").Where(d => d.TryGetProperty("capacityInKB", out _)).ToArray();
        if (disks.Length != 1)
            throw new SafeError("Expected one virtual disk. Verify the imported appliance and disk in vCenter.");
        return (disks[0].GetProperty("key").GetInt32(), disks[0].GetProperty("capacityInKB").GetInt64() * 1024);
    }

    public async Task<string?> Find(Connection c, Plan plan, Node node, CancellationToken ct)
    {
        var vc = new Govc(tools, c, ct);
        Datacenter(plan.ForNode(node), await vc.Instance());
        await CheckScope(vc, c, plan.ForNode(node), plan.Folder?.Id, ct);
        var json = await vc.Run(["find", "-json", "-i", "/", "-type", "m", "-name", node.Name]);
        var ids = JsonSerializer.Deserialize<string[]>(json) ?? [];
        if (ids.Length == 0) return null;
        if (ids.Length != 1 || (node.Id != null && node.Id != ids[0]))
            throw new SafeError($"Conflicting VM identity for {node.Name}. Verify the original VM and resolve duplicate names.");
        await Inspect(vc, plan.ForNode(node), node with { Id = ids[0] });
        return ids[0];
    }

    public async Task<string> Import(Connection c, Plan plan, Node node, string ova, CancellationToken ct)
    {
        var vc = new Govc(tools, c, ct);
        var p = plan.ForNode(node);
        var dc = Datacenter(p, await vc.Instance());
        if (node.Id != null || await Find(c, plan, node, ct) != null)
            throw new SafeError($"A VM already exists for {node.Name}. Check vCenter tasks before retrying.");
        var options = JsonSerializer.Serialize(new
        {
            DiskProvisioning = "thin",
            IPAllocationPolicy = "dhcpPolicy",
            IPProtocol = "IPv4",
            PowerOn = false,
            Annotation = Marker(node)
        });
        await vc.Run(["import.ova", "-json", "-dc", dc, "-pool", p.Pool, "-folder", p.Folder, "-ds", p.Datastore,
            "-net", p.Network, "-name", node.Name, "-options=-", ova], 1800, options);
        return await Find(c, plan, node, ct)
            ?? throw new SafeError($"Import of {node.Name} could not be confirmed. Inspect the vCenter task and VM folder.");
    }

    private static string Extra(ManagedObject vm, string key) =>
        vm.Items("config.extraConfig").Where(x => x.GetProperty("key").GetString() == key)
            .Select(x => x.GetProperty("value").ToString()).SingleOrDefault() ?? "";

    public async Task<string> Configure(Connection c, Plan plan, Node node, string config, CancellationToken ct)
    {
        var vc = new Govc(tools, c, ct);
        Datacenter(plan.ForNode(node), await vc.Instance());
        await CheckScope(vc, c, plan.ForNode(node), plan.Folder?.Id, ct);
        var vm = await Inspect(vc, plan.ForNode(node), node);
        var cpu = plan.Cpu(node);
        var memory = 1024 * plan.Ram(node);
        var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(config));
        bool Matches(ManagedObject current) =>
            current.Number("config.hardware.numCPU") == cpu && current.Number("config.hardware.memoryMB") == memory &&
            Extra(current, "disk.enableUUID").ToUpperInvariant() is "1" or "TRUE" &&
            Extra(current, "guestinfo.talos.config") == encoded;

        var disk = Disk(vm);
        if (Matches(vm) && disk.Bytes == plan.DiskSize(node) * GiB) return DiskIdentity(vm);
        if (disk.Bytes > plan.DiskSize(node) * GiB || vm.Text("runtime.powerState") != "poweredOff")
            throw new SafeError($"Hardware or guestinfo drift on {node.Name}. Check disk size and power state before retrying.");
        if (disk.Bytes < plan.DiskSize(node) * GiB)
            await vc.Run(["vm.disk.change", "-vm", vm.Id, "-disk.key", disk.Key.ToString(), "-size", $"{plan.DiskSize(node)}G"], 300);
        if (!Matches(vm))
        {
            // govc reads -f from the pipe. No config in argv, environment or temporary files.
            await vc.Run(["vm.change", "-vm", vm.Id, "-c", cpu.ToString(), "-m", memory.ToString(),
                "-e", "disk.enableUUID=1", "-f", "guestinfo.talos.config=/dev/stdin"], 180, encoded);
        }
        vm = await Inspect(vc, plan.ForNode(node), node);
        if (!Matches(vm) || Disk(vm).Bytes != plan.DiskSize(node) * GiB)
            throw new SafeError($"Configuration of {node.Name} could not be verified. Inspect the VM reconfiguration task.");
        return DiskIdentity(vm);
    }

    public async Task PowerOn(Connection c, Plan plan, Node node, CancellationToken ct)
    {
        var vc = new Govc(tools, c, ct);
        Datacenter(plan.ForNode(node), await vc.Instance());
        await CheckScope(vc, c, plan.ForNode(node), plan.Folder?.Id, ct);
        var vm = await Inspect(vc, plan.ForNode(node), node);
        if (vm.Text("runtime.powerState") == "poweredOn") return;
        if (vm.Text("runtime.powerState") != "poweredOff" || Extra(vm, "guestinfo.talos.config") == "")
            throw new SafeError($"Verify the power state and Talos configuration of {node.Name} before retrying.");
        await vc.Run(["vm.power", "-on", vm.Id], 300);
        if ((await vc.Read(vm.Id, "runtime.powerState")).Text("runtime.powerState") != "poweredOn")
            throw new SafeError($"Power-on of {node.Name} could not be confirmed. Check vCenter tasks.");
    }

    public async Task<string> Address(Connection c, Plan plan, Node node, CancellationToken ct)
    {
        var vc = new Govc(tools, c, ct);
        Datacenter(plan.ForNode(node), await vc.Instance());
        await CheckScope(vc, c, plan.ForNode(node), plan.Folder?.Id, ct);
        var vm = await Inspect(vc, plan.ForNode(node), node, requireIdle: false);
        var deadline = DateTime.UtcNow.AddMinutes(6);
        while (DateTime.UtcNow < deadline)
        {
            var guest = await vc.Read(vm.Id, "guest.ipAddress", "guest.net", "runtime.powerState");
            if (guest.Text("runtime.powerState") != "poweredOn")
                throw new SafeError($"{node.Name} is not powered on. Inspect vCenter tasks and the VM console.");

            var addresses = guest.Items("guest.net")
                .Where(nic => nic.TryGetProperty("ipAddress", out var ips) && ips.ValueKind == JsonValueKind.Array)
                .SelectMany(nic => nic.GetProperty("ipAddress").EnumerateArray().Select(ip => ip.GetString()))
                .Prepend(guest.Text("guest.ipAddress"))
                .Where(ip => ip != plan.Vip && IPAddress.TryParse(ip, out var parsed) && parsed.ToString() == ip &&
                    parsed.GetAddressBytes() is [> 0 and < 224 and not 127, _, _, _] && !ip.StartsWith("169.254."))
                .Distinct().ToArray();
            if (addresses.Length > 0) return addresses[0]!;
            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
        throw new SafeError($"No usable guest IPv4 for {node.Name} after six minutes. Check DHCP, port group, vmtoolsd guest agent and VM console.");
    }
}
