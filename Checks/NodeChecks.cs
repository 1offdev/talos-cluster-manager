using Manager;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

static class NodeChecks
{
    public static async Task Run(string root)
    {
        var options = new DbContextOptionsBuilder<Store>().UseSqlite($"Data Source={root}/node-tracking.db").Options;
        await using var db = new Store(options);
        await db.Database.EnsureCreatedAsync();
        var vm = new Vmware(new ObservationTools());
        var ct = CancellationToken.None;
        var conn = new Connection("https://vcenter.invalid", "user", "fixture");
        var placement = new Placement("11111111-1111-1111-1111-111111111111/Datacenter:dc", "ComputeResource:cluster",
            "ResourcePool:pool", "Datastore:storage", "Network:network", "Folder:root");
        var plan = new Plan("testing", "192.0.2.1", placement, Folder: new ClusterFolder("testing", "Folder:vm"));
        var node = new Node("testing-01234567-cp1", true, "VirtualMachine:vm1", "192.0.2.2", DiskIdentity: "uuid=disk");
        var rootOverride = Environment.GetEnvironmentVariable("TALOS_MANAGER_VM_ROOT");
        Node[] data;
        try
        {
            Environment.SetEnvironmentVariable("TALOS_MANAGER_VM_ROOT", placement.Folder);
            var unknown = await vm.ReadNodes(conn, plan with { Vip = "" }, [node], ct);
            if (unknown.Single().Ip != null) throw new Exception("Ambiguous guest IP guessed before VIP selection.");
            data = await vm.ReadNodes(conn, plan, unknown, ct);
            await CheckRestore(conn, plan, node);
            await Reject(() => vm.ReadNodes(conn, plan, [node with { DiskIdentity = "uuid=other" }], ct));
            await Reject(() => vm.ReadNodes(conn, plan, [node with { Name = "renamed" }], ct));
            await Reject(() => vm.ReadNodes(conn, plan with { Placement = placement with { Folder = "Folder:other" } }, [node], ct));
        }
        finally { Environment.SetEnvironmentVariable("TALOS_MANAGER_VM_ROOT", rootOverride); }

        if (data.Single().Ip != "192.0.2.3" || data.Single().Mac != "00:50:56:01:02:ab")
            throw new Exception("Incorrect NIC or VIP selected.");
        if (!ConsoleService.SameMachines([node], data) ||
            ConsoleService.SameMachines([node], [node with { DiskIdentity = "different" }]) ||
            ConsoleService.SameMachines([node], [node with { Id = "other" }]) ||
            ConsoleService.SameMachines([node], [node with { Name = "renamed" }]) ||
            ConsoleService.SameMachines([node, node], [node, node]) ||
            ConsoleService.SameMachines([node], []))
            throw new Exception("Recovery must match unique VM names, IDs and disks across DHCP changes.");
        db.Jobs.Add(new Job { Name = plan.Name, Vip = plan.Vip, Plan = plan, Status = "Complete", Nodes = [node] });
        await db.SaveChangesAsync();
        var job = await db.Jobs.AsNoTracking().SingleAsync();
        var stale = await db.Jobs.AsNoTracking().SingleAsync();
        if (!await ConsoleService.RecordNodes(db, job, data, ct)) throw new Exception("Observation missing.");
        if (await ConsoleService.RecordNodes(db, stale, [node with { Mac = data[0].Mac }], ct))
            throw new Exception("Stale observer overwrote a newer lease.");
        await using var reopened = new Store(options);
        var saved = await reopened.Jobs.AsNoTracking().SingleAsync();
        if (saved.Nodes.Single().PreviousIp != node.Ip || saved.Nodes.Single().Mac != data[0].Mac ||
            !saved.History.Single().Contains("192.0.2.2 → 192.0.2.3"))
            throw new Exception("Address history lost on restart.");
        if (await ConsoleService.RecordNodes(reopened, saved, data, ct) ||
            await ConsoleService.RecordNodes(reopened, saved, [data[0] with { Ip = null }], ct))
            throw new Exception("No-op or missing guest IP replaced the last verified lease.");
        await Reject(() => ConsoleService.RecordNodes(reopened, saved, [data[0] with { Ip = plan.Vip }], ct));
        await reopened.Jobs.ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, "Teardown queued"));
        if (await ConsoleService.RecordNodes(reopened, job, [data[0] with { Ip = "192.0.2.4" }], ct))
            throw new Exception("Advanced teardown was overwritten.");
        Console.WriteLine("PASS VM identity, MAC association, DHCP changes, VIP exclusion, history, restart and concurrent updates");
    }

    private static async Task Reject(Func<Task> action)
    {
        try { await action(); }
        catch (SafeError) { return; }
        throw new Exception("Expected VM identity, address or scope rejection.");
    }

    private static async Task CheckRestore(Connection connection, Plan plan, Node control)
    {
        var tools = new ObservationTools();
        IRestoreInspection inventory = new Vmware(tools);
        Task<VmComparison[]> Inspect(params Node[] nodes) => inventory.CompareInventory(connection, plan, nodes, default);
        if ((await Inspect(control)).Single().Problem != null)
            throw new Exception("Healthy restored inventory failed comparison.");
        var worker = new Node("testing-01234567-w1", false, "VirtualMachine:vm2", DiskIdentity: "uuid=worker");
        if ((await Inspect(control, worker))[1].Problem?.Contains("absent") != true ||
            (await Inspect(control with { DiskIdentity = null }))[0].Problem?.Contains("unavailable") != true ||
            (await Inspect(control with { DiskIdentity = "uuid=other" }))[0].Problem?.Contains("Disk identity changed") != true)
            throw new Exception("Stale backup or disk identity was overlooked.");
        tools.Extra = true;
        if ((await Inspect(control))[1].Problem?.Contains("Unrecorded") != true ||
            (await Inspect(control, worker))[2].Problem?.Contains("different VM ID") != true)
            throw new Exception("Untracked worker or replacement missed.");
        tools.Changing = true;
        await Reject(() => Inspect(control));
        await Reject(() => Inspect(control, control));
        await Reject(() => inventory.CompareInventory(connection,
            plan with { Placement = plan.Placement with { Datacenter = "other" } }, [control], default));
        Console.WriteLine("PASS read-only vCenter comparison, stale backups, disk changes, extra, missing and replaced workers, concurrent inventory change");
    }

    private sealed class ObservationTools : ITools
    {
        public bool Extra;
        public bool Changing;
        public Task<Result> Run(string tool, string[] args, CancellationToken ct, Dictionary<string, string>? env = null,
            string? cwd = null, int seconds = 120, string? input = null)
        {
            if (tool != "govc" || args.Contains("config.extraConfig")) throw new Exception("Overbroad inventory operation.");
            if (args[0] == "about")
                return Task.FromResult(new Result(0, """{"about":{"apiType":"VirtualCenter","instanceUuid":"11111111-1111-1111-1111-111111111111"}}""", ""));
            if (args is ["collect", "-json", "-type", "m", "Folder:root", "name"])
            {
                static string Row(string id, string name) => JsonSerializer.Serialize(new
                {
                    obj = new { type = "VirtualMachine", value = id },
                    changeSet = new[] { new { name = "name", val = name } }
                });
                var result = Row("vm1", "testing-01234567-cp1") + Row("vm5", "other-01234567-w1");
                if (Extra) result += Row("vm3", "testing-01234567-w1");
                if (Changing) Extra = !Extra;
                return Task.FromResult(new Result(0, result, ""));
            }
            if (args[0] != "collect" || args[2] != "VirtualMachine:vm1") throw new Exception("Unscoped VM probe.");
            var values = new Dictionary<string, object>
            {
                ["name"] = "testing-01234567-cp1",
                ["config.annotation"] = "Talos Cluster Manager / testing-01234567-cp1",
                ["config.template"] = false,
                ["runtime.connectionState"] = "connected",
                ["runtime.powerState"] = "poweredOn",
                ["parent"] = new { type = "Folder", value = "vm" },
                ["resourcePool"] = new { type = "ResourcePool", value = "pool" },
                ["network"] = new { _value = new[] { new { type = "Network", value = "network" } } },
                ["datastore"] = new { _value = new[] { new { type = "Datastore", value = "storage" } } },
                ["config.hardware.device"] = new
                {
                    _value = new object[] {
                        new { key = 2000, capacityInKB = 52428800, backing = new { uuid = "disk" } },
                        new { key = 4000, macAddress = "00:50:56:01:02:AB" }
                    }
                },
                ["guest.ipAddress"] = "192.0.2.1",
                ["guest.net"] = new
                {
                    _value = new[] {
                        new { macAddress = "00:50:56:01:02:ac", ipAddress = new[] { "198.51.100.1" } },
                        new { macAddress = "00:50:56:01:02:ab", ipAddress = new[] { "192.0.2.1", "192.0.2.3", "::1" } }
                    }
                }
            };
            var output = JsonSerializer.Serialize(values.Where(x => args.Contains(x.Key)).Select(x => new { name = x.Key, val = x.Value }));
            return Task.FromResult(new Result(0, output, ""));
        }
    }
}

sealed partial class Fixture : IRestoreInspection
{
    Task<VmComparison[]> IRestoreInspection.CompareInventory(Connection connection, Plan plan, Node[] saved, CancellationToken ct)
    {
        VmComparison[] rows = [.. saved.Select(n => new VmComparison(n.Name, n.Id, null)),
            new("demo-w99", "vm-99", "Unrecorded VM with this deployment prefix.")];
        return Task.FromResult(rows);
    }
}
