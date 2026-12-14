using Manager;
using Microsoft.Extensions.DependencyInjection;

if (args.Length != 2 || !ushort.TryParse(args[0], out var port))
    throw new ArgumentException("Use VmwareChecks/run.sh to launch the isolated simulator.");
var connection = new Connection($"https://127.0.0.1:{port}/", "user", "pass", File.ReadAllText(args[1]));
await Toolchain.Current.Prepare(true, false, default);
if (!Toolchain.Current.Ready) throw new Exception(Toolchain.Current.Problem);
var tools = new Tools();
var vm = new Vmware(tools);
var ct = CancellationToken.None;
var about = await tools.Run("govc", ["about", "-json"], ct, new()
{
    ["GOVC_URL"] = connection.Url + "sdk",
    ["GOVC_USERNAME"] = connection.Username,
    ["GOVC_PASSWORD"] = connection.Password,
    ["GOVC_TLS_CA_CERTS"] = args[1],
    ["GOVC_PERSIST_SESSION"] = "false",
});
if (about.Code != 0 || !about.Output.Contains("(govmomi simulator)"))
    throw new Exception("Expected loopback vcsim.");

async Task Reject(Func<Task> operation, string reason)
{
    try { await operation(); }
    catch (SafeError e) when (e.Message.Contains(reason)) { return; }
    throw new Exception($"Expected rejection for {reason}.");
}

var p = new Placement();
Console.WriteLine("Testing certificate rejection. Two TLS handshake failures are expected.");
await Reject(() => vm.Discover(connection with { CaPem = "" }, p, ct), "chain is untrusted");
await Reject(() => vm.Discover(connection with { Url = $"https://localhost:{port}/" }, p, ct), "hostname or IP mismatch");
await Reject(() => vm.Discover(connection with { CaPem = connection.CaPem + "junk" }, p, ct), "Invalid trusted CA PEM");
connection = connection with { CaPem = "\uFEFF" + connection.CaPem.ReplaceLineEndings("\r\n") };
var d = await vm.Discover(connection, p, ct);
p = p with { Datacenter = d.Datacenters.Single(x => x.Name == "DC1").Id };
d = await vm.Discover(connection, p, ct);
p = p with
{
    Compute = d.Computes.Single(x => x.Id.StartsWith("ClusterComputeResource:")).Id,
    Folder = d.Folders.Single(x => x.Name.EndsWith("/vm/F0")).Id
};
d = await vm.Discover(connection, p, ct);
p = p with
{
    Pool = d.Pools.Single(x => x.Name.EndsWith("RP1")).Id,
    Datastore = d.Datastores.Single().Id,
    Network = d.Networks.Single(x => x.Id.StartsWith("DistributedVirtualPortgroup:")).Id
};
var pool = new PoolRequest("Dedicated team", p.Pool);
await Reject(() => vm.CreatePool(connection, p, pool with { Name = "../unsafe" }, ct), "single child pool");
await Reject(() => new Vmware(new WithoutDelete(tools)).CreatePool(connection, p, pool, ct), "Missing privileges");
await vm.CreatePool(connection, p, pool, ct);
var poolId = await vm.InspectPool(connection, p, pool, ct) ?? throw new Exception("Expected a child pool.");
await Reject(() => vm.CreatePool(connection, p, pool, ct), "already exists");
if (!(await vm.Discover(connection, p, ct)).Pools.Any(r => r.Id == poolId)) throw new Exception("Child pool missing from inventory.");
Console.WriteLine("PASS child resource pool creation, safe names, privileges and duplicate prevention.");
var plan = new Plan("demo", "192.0.2.1", p);
var node = new Node("demo-00000001-cp1", true);
// vcsim's synthetic hosts have less than 4 GiB free. Exercise import separately.
await Reject(() => vm.Preflight(connection, plan, [node], ct), "Insufficient host capacity");
Environment.SetEnvironmentVariable("TALOS_MANAGER_VM_ROOT", p.Folder);
if ((await vm.Discover(connection, p, ct)).Folders.Single().Id != p.Folder) throw new Exception("Folder scope not applied");
await Reject(() => vm.CreateFolder(connection, p with { Folder = "Folder:other" }, "Team A", ct), "outside");
var folder = await vm.Folder(connection, p, "Team A", ct);
if (folder.Id != null) throw new Exception("Unexpected folder");
await Reject(() => vm.Folder(connection, p, "../unsafe", ct), "single VM folder");
await vm.CreateFolder(connection, p, folder.Name, ct);
folder = await vm.Folder(connection, p, folder.Name, ct);
if (folder.Id == null || folder.Occupied) throw new Exception("Expected empty folder");
plan = (plan with { Folder = folder }).Target();
await using var provider = new ServiceCollection().AddHttpClient().BuildServiceProvider();
var ova = await new TalosEngine(tools, provider.GetRequiredService<IHttpClientFactory>()).Image(ct);
var id = await vm.Import(connection, plan, node, ova, ct);
await Reject(() => vm.Import(connection, plan, node, ova, ct), "already exists");
node = node with { Id = id };
if (!(await vm.Folder(connection, p, folder.Name, ct)).Occupied) throw new Exception("Missed occupied folder");
var config = new string('x', 12000);
node = node with { DiskIdentity = await vm.Configure(connection, plan, node, config, ct) };
await vm.PowerOn(connection, plan, node, ct);
var observation = (await vm.ReadNodes(connection, plan with { Placement = p }, [node], ct)).Single();
if (observation.Mac == null || observation.Id != id || observation.DiskIdentity != node.DiskIdentity)
    throw new Exception("Read-only network observation lost VM identity.");
var candidate = (await vm.DiscoverClusters(connection, p, ct)).Single();
if (candidate.Key != "demo-00000001" || candidate.Nodes.Single() != observation ||
    candidate.Warning?.StartsWith("Incomplete group") != true || candidate.Plan.Target().Placement != plan.Placement)
    throw new Exception("Unexpected rediscovery result. " + candidate.Warning);
await Reject(() => vm.DiscoverClusters(connection, p with { Folder = "Folder:other" }, ct), "outside");
Console.WriteLine("PASS read-only scoped discovery, MAC observation and incomplete cluster detection.");
var second = new Node("demo-00000001-cp2", true);
second = second with { Id = await vm.Import(connection, plan, second, ova, ct) };
second = second with { DiskIdentity = await vm.Configure(connection, plan, second, config, ct) };
await vm.Separate(connection, plan, "separate-demo", [node, second], ct);
if (!await vm.HasRule(connection, plan, "separate-demo", [node, second], ct)) throw new Exception("Missing rule");
await Reject(() => vm.HasRule(connection, plan, "separate-demo", [node], ct), "membership");
await vm.Destroy(connection, plan, second, ct);
Console.WriteLine("PASS DRS separation and membership drift");
vm = new Vmware(new Tools());
if (await vm.Find(connection, plan, node, ct) != id) throw new Exception("Lost VM identity.");
await vm.Preflight(connection, plan, [node], ct);
await vm.Configure(connection, plan, node, config, ct);
await vm.PowerOn(connection, plan, node, ct);
await Reject(() => vm.Configure(connection, plan, node, "different", ct), "drift");
await Reject(() => vm.Find(connection, plan, node with { Id = "VirtualMachine:vm-wrong" }, ct), "Conflicting");
Console.WriteLine("PASS govc TLS, inventory, roles, capacity rejection, OVA import, hardware, guestinfo, power and reconciliation.");
await Reject(() => vm.Destroy(connection, plan with { Disk = 80 }, node, ct), "Storage changed");
await Reject(() => vm.Destroy(connection, plan, node with { Name = "other" }, ct), "ownership");
await Reject(() => vm.Destroy(connection, plan, node with { DiskIdentity = "other" }, ct), "Disk identity changed");
var limited = new Vmware(new WithoutDelete(tools));
await Reject(() => limited.Destroy(connection, plan, node, ct), "Missing privileges");
await vm.Destroy(connection, plan, node, ct);
if (await vm.CheckDestroy(connection, plan, node, ct)) throw new Exception("VM still exists");
if (await vm.Folder(connection, p, folder.Name, ct) != folder) throw new Exception("Folder was not retained");
Console.WriteLine("PASS VM folder creation, occupied detection, ownership checks and scoped teardown.");

var custom = plan with { ControlCount = 1, WorkerCount = 0, Groups = [new("runner", 1, 4, 8, 60)] };
foreach (var machine in new[] { new Node("demo-00000003-n2-cp1", true), new Node("demo-00000003-n2-runner-w1", false, Group: "runner") })
{
    var imported = machine with { Id = await vm.Import(connection, custom, machine, ova, ct) };
    await vm.Configure(connection, custom, imported, config, ct);
}
var recovered = (await vm.DiscoverClusters(connection, p, ct)).Single();
if (recovered.Warning != null || recovered.Plan.ControlCount != 1 || recovered.Plan.WorkerCount != 0 ||
    recovered.Plan.Groups?.Single() is not { Name: "runner", Disk: 60, Cpu: 4, Ram: 8 })
    throw new Exception("Custom topology discovery failed. " + recovered.Warning);
var inspection = (IRestoreInspection)vm;
var recorded = custom with { Placement = p };
var compared = await inspection.CompareInventory(connection, recorded, recovered.Nodes, ct);
if (compared.Length != 2 || compared.Any(row => row.Problem != null))
    throw new Exception("Saved workers did not match visible inventory.");
var oldCopy = await inspection.CompareInventory(connection, recorded, recovered.Nodes.Where(n => n.Control).ToArray(), ct);
if (oldCopy.Length != 2 || oldCopy.Count(row => row.Problem?.Contains("Unrecorded") == true) != 1)
    throw new Exception("An older backup failed to expose an additional grouped worker.");
Environment.SetEnvironmentVariable("TALOS_MANAGER_VM_ROOT", null);
try
{
    var entireDc = await inspection.CompareInventory(connection, recorded, recovered.Nodes, ct);
    if (!entireDc.SequenceEqual(compared)) throw new Exception("Comparison differed across datacenter and folder.");
}
finally { Environment.SetEnvironmentVariable("TALOS_MANAGER_VM_ROOT", p.Folder); }
Console.WriteLine("PASS post-restore inspection and additional worker detection across datacenter and folder scopes.");
foreach (var machine in recovered.Nodes) await vm.Destroy(connection, custom, machine, ct);
Console.WriteLine("PASS custom topology discovery and worker sizing.");

// vcsim uses a privileged test identity. Narrow the role response for this negative test.
sealed class WithoutDelete(ITools inner) : ITools
{
    public async Task<Result> Run(string tool, string[] args, CancellationToken ct, Dictionary<string, string>? env = null,
        string? cwd = null, int seconds = 120, string? input = null)
    {
        if (args[0] == "vm.destroy") throw new Exception("Destructive command issued without permission");
        var result = await inner.Run(tool, args, ct, env, cwd, seconds, input);
        return args[0] == "role.ls"
            ? result with { Output = result.Output.Replace("VirtualMachine.Inventory.Delete", "unavailable").Replace("Resource.CreatePool", "unavailable") }
            : result;
    }
}
