using Manager;
using Microsoft.EntityFrameworkCore;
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
    catch (SafeError e) when (e.Message.Contains(reason) && !e.Message.Contains("private-fixture-value")) { return; }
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
var setup = new VCenterSetup(tools, connection, ct);
var layout = new SetupRequest(p, SetupTemplate.Default, "svc-example", false);
var strict = new VCenterSetup(new StrictCollector(tools), connection, ct);
var preview = await strict.Review(layout);
var reader = new VCenterSetup(new InventoryReader(tools), connection, ct);
await Reject(() => reader.ExportLayout(layout, "bad/domain"), "SSO domain");
await Reject(() => reader.ExportLayout(layout with { Account = "admin" }, preview.Domain), "dedicated");
var export = await reader.ExportLayout(layout, preview.Domain);
if (!export.Browse.SequenceEqual(preview.Browse) || !export.Targets.SequenceEqual(preview.Targets))
    throw new Exception("Inventory-only plan diverged from attended setup.");
var scripts = await reader.Scripts(export, readOnlyReview: true);
await ScriptChecks.Validate(scripts, export, null);
await Reject(() => reader.Scripts(export with { Labels = [.. export.Labels.Take(2), "/unexpected", .. export.Labels.Skip(3)] }), "Parent paths changed");
await Reject(() => reader.VerifyExisting(layout), "service account");
var noDrs = new VCenterSetup(new StrictCollector(tools, true), connection, ct);
await Reject(() => noDrs.Review(layout), "compute resource lookup (configurationEx)");
await noDrs.Review(layout with { Template = layout.Template with { CreatePools = false } });
var standalone = p with { Compute = d.Computes.First(x => x.Id.StartsWith("ComputeResource:")).Id };
var hostInventory = await vm.Discover(connection, standalone, ct);
standalone = standalone with
{
    Pool = hostInventory.Pools.First().Id,
    Network = hostInventory.Networks.First().Id,
    Datastore = hostInventory.Datastores.First().Id
};
var separated = new Plan("demo", "192.0.2.1", standalone, SeparateControls: true);
await Reject(() => vm.Preflight(connection, separated, [], ct), $"standalone ESXi host ({standalone.Compute})");
await Reject(() => new Vmware(new StrictCollector(tools, true)).Preflight(connection, separated with { Placement = p }, [], ct),
    "compute resource lookup (configurationEx)");
await Reject(() => new Vmware(new StrictCollector(tools, drsOff: true)).Preflight(connection, separated with { Placement = p }, [], ct),
    $"DRS is off for {p.Compute}");
Console.WriteLine("PASS distinct standalone host, unreadable cluster settings and disabled DRS diagnostics");
var single = await noDrs.Review(layout with { Parent = standalone });
if (single.Browse.Any(id => id.StartsWith("HostSystem:"))) throw new Exception("Standalone host has a direct grant.");
var rootPool = (await new Govc(tools, connection, ct).Read(p.Compute, "resourcePool")).Ref("resourcePool");
await Reject(() => reader.ExportLayout(layout with { Parent = p with { Pool = rootPool },
    Template = layout.Template with { CreatePools = false } }, preview.Domain), "root resource pool");
Console.WriteLine("PASS strict property collector, standalone compute and existing pool without DRS queries");
await Reject(() => setup.Review(layout with { Template = layout.Template with { Environments = ["Test", "test"] } }), "distinct");
await Reject(() => setup.Review(layout with { Template = layout.Template with { Folder = "../other" } }), "distinct");
await Reject(() => setup.Apply(preview, "Test!1234-secret<&", step =>
    step.StartsWith("Create resource pool") ? throw new SafeError("Interrupted setup") : Task.CompletedTask), "Interrupted setup");
var paused = await setup.Review(layout with { Resume = true });
if (paused.Root == null || paused.Targets[0].Folder == null || paused.Targets.Any(x => x.Pool != null))
    throw new Exception("Partial layout not reconciled");
var receipts = new List<string>();
var profiles = await setup.Apply(paused, "Test!1234-secret<&", step => Task.CompletedTask, (key, _) =>
{
    receipts.Add(key);
    return Task.CompletedTask;
});
if (profiles.Length != 3 || profiles.Select(x => x.Placement.Folder).Distinct().Count() != 3 ||
    profiles.Select(x => x.Placement.Pool).Distinct().Count() != 3) throw new Exception("Wrong layout");
var serviceLogin = connection with { Username = preview.Principal, Password = "Test!1234-secret<&" };
using (var services = new ServiceCollection().AddDbContextFactory<Store>(o =>
    o.UseSqlite($"Data Source={Path.Combine(Path.GetDirectoryName(args[1])!, "scope.db")}")).BuildServiceProvider())
{
    var factory = services.GetRequiredService<IDbContextFactory<Store>>();
    await using var db = await factory.CreateDbContextAsync(ct);
    await SetupEndpoints.Initialize(db);
    var instance = p.Datacenter.Split('/')[0];
    foreach (var key in receipts)
        await db.Database.ExecuteSqlAsync($"INSERT INTO SetupInventory VALUES({instance},{preview.Principal},{key},'Created')", ct);
    var scoped = new Vmware(tools, factory);
    var allowed = await scoped.DiscoverPlacement(serviceLogin, p, ct);
    if (allowed.Computes.Single().Id != p.Compute || allowed.Computes.Single().EffectiveHosts is not > 0 ||
        !allowed.Pools.Select(r => r.Id).ToHashSet().SetEquals(profiles.Select(r => r.Placement.Pool)) ||
        !allowed.Folders.Select(r => r.Id).ToHashSet().SetEquals(profiles.Select(r => r.Placement.Folder)) ||
        allowed.Pools.Any(r => r.CanCreatePool != false) || allowed.Datastores.Single().FreeGiB is null ||
        allowed.Networks.Single().Id != p.Network) throw new Exception("Incorrect setup grant scope.");
    var unrestricted = await scoped.DiscoverPlacement(connection, p, ct);
    if (unrestricted.Computes.Length < 2 || !unrestricted.Folders.Any(f => f.Id == p.Folder))
        throw new Exception("Unexpected restriction on a separately administered account.");
    var target = profiles[0].Placement;
    var scopePlan = new Plan("sample", "192.0.2.1", target);
    await scoped.Preflight(serviceLogin, scopePlan, [], ct);
    await Reject(() => scoped.Preflight(serviceLogin, scopePlan with { Placement = p }, [], ct), "outside");
    await Reject(() => scoped.Folder(serviceLogin, target with { Folder = p.Folder }, "sample", ct), "outside");
    await Reject(() => scoped.InspectPool(serviceLogin, target, new("extra", target.Pool), ct), "assigned");
    await Reject(() => scoped.Preflight(serviceLogin, scopePlan with { Groups = [new("batch", 1, 2, 4, 50, Pool: p.Pool)] },
        [new("sample-worker", false, Group: "batch")], ct), "outside");
    Console.WriteLine("PASS recorded folder, pool, compute, network and datastore scope including worker overrides");
}
var serviceReview = new VCenterSetup(new InventoryReader(tools, true), serviceLogin, ct);
if (!(await serviceReview.VerifyExisting(layout)).SequenceEqual(profiles))
    throw new Exception("Independent profile verification returned different destinations.");
await Reject(() => new VCenterSetup(new InventoryReader(new WithoutDelete(tools), true), serviceLogin, ct)
    .VerifyExisting(layout), "Missing privileges");
await Reject(() => serviceReview.VerifyExisting(layout with { Template = layout.Template with { Folder = "Missing" } }),
    "Managed folder missing");
Console.WriteLine("PASS inventory-only scripts, standalone grants, limited verification and denied rights");
await Reject(() => setup.Review(layout), "already exists");
var resumed = await setup.Review(layout with { Resume = true });
if (resumed.NewRoles.Length != 0 || resumed.Targets.Any(x => x.Folder == null || x.Pool == null)) throw new Exception("Lost setup state");
await setup.Apply(resumed, "Test!1234-secret<&", step => step.StartsWith("Verify") ? Task.CompletedTask : throw new Exception("Repeated mutation"));
await Reject(() => new VCenterSetup(new WithoutDelete(tools), connection, ct).Review(layout with { Resume = true }), "different definition");
var oldRoles = new LegacyPoolRole(tools);
await Reject(() => new VCenterSetup(oldRoles, connection, ct).Review(layout with { Resume = true }),
    "TCM-Compute is missing VirtualMachine.Config.AddNewDisk, VirtualMachine.Config.AdvancedConfig");
var restricted = new Vmware(oldRoles);
var destination = profiles[0].Placement;
await Reject(() => restricted.Preflight(connection, new Plan("sample", "192.0.2.1", destination),
    [new Node("sample-cp1", true)], ct), $"Missing privileges on {destination.Pool}. Check VirtualMachine.Config.AddNewDisk, VirtualMachine.Config.AdvancedConfig");
Console.WriteLine("PASS legacy pool role rejected at setup and before VM import");
var detected = await setup.SuggestParents(await vm.Discover(connection, p, ct), p, [], layout.Template);
if (detected.Folder != p.Folder || detected.Compute != p.Compute || detected.Pool != p.Pool)
    throw new Exception("Expected live parent detection without profiles");
await Reject(() => setup.InspectCleanup(layout with { Parent = standalone }, new(true, true, true, true), [], []), "compute resource");
Console.WriteLine("PASS inventory-only placement and wrong compute detection");
await vm.CreateFolder(connection, p, "Development", ct);
var unrelated = await vm.Folder(connection, p, "Development", ct);
var cleanupOptions = new CleanupOptions(true, true, true, true);
await Reject(() => setup.InspectCleanup(layout with { Parent = p with { Folder = resumed.Root! } }, cleanupOptions, [], []), "Parent VM folder");
await Reject(() => setup.InspectCleanup(layout with { Parent = p with { Pool = destination.Pool } }, cleanupOptions, [], []), "Parent resource pool");
await Reject(() => setup.InspectCleanup(layout with { Account = "svc-missing" }, cleanupOptions, [], []), "was not found");
var cleanup = await setup.InspectCleanup(layout, cleanupOptions, [], []);
if (cleanup.Items.Count(i => i.Remove && i.Kind == "Role") != 4) throw new Exception("Incomplete cleanup review");
await vm.CreateFolder(connection, profiles[0].Placement, "Occupied", ct);
await Reject(() => setup.InspectCleanup(layout, cleanupOptions, [], []), "unrecognized");
var occupied = await vm.Folder(connection, profiles[0].Placement, "Occupied", ct);
var retained = new Plan("history", "192.0.2.3", profiles[0].Placement, Folder: occupied);
var reuse = retained with { Folder = occupied with { CreatedByManager = false } };
var protectedReview = await setup.InspectCleanup(layout, cleanupOptions, [], [reuse]);
if (protectedReview.Items.Any(i => i.Remove && (i.Id == occupied.Id || i.Id == destination.Folder || i.Id == resumed.Root) && i.Kind == "Folder"))
    throw new Exception("Reused folder or parent targeted for cleanup");
var childPool = new PoolRequest("Nested", destination.Pool);
await vm.CreatePool(connection, destination, childPool, ct);
await Reject(() => setup.InspectCleanup(layout, cleanupOptions, [], [retained]), "Unexpected child pool");
var childId = await vm.InspectPool(connection, destination, childPool, ct) ?? throw new Exception("Missing pool");
retained = retained with { Placement = destination with { Pool = childId }, NewPool = childPool with { Id = childId } };
cleanup = await setup.InspectCleanup(layout, cleanupOptions, [], [retained]);
if (cleanup.Items.Any(i => i.Id == unrelated.Id) ||
    !cleanup.Items.Any(i => i.Id == childId && i.Remove && i.InventoryPath!.EndsWith("/Talos-Development/Nested")) ||
    !cleanup.Items.Any(i => i.Id == occupied.Id && i.InventoryPath!.EndsWith("/Talos Managed/Development/Occupied")))
    throw new Exception("Incorrect folder or pool scope");
await ScriptChecks.Validate(await setup.Scripts(cleanup.Layout, cleanup), cleanup.Layout, cleanup);
var mover = new Govc(tools, connection, ct);
foreach (var item in cleanup.Items.Where(i => i.Remove))
{
    Console.WriteLine($"Testing removal {item.Kind} {item.Name}");
    if (item.Id == occupied.Id)
    {
        await mover.Run(["object.mv", resumed.Root!, unrelated.Id!]);
        await Reject(() => setup.RemoveItem(cleanup.Layout, item), "Inventory path changed");
        await mover.Run(["object.mv", resumed.Root!, p.Folder]);
    }
    await setup.RemoveItem(cleanup.Layout, item);
    if (item.Kind == "Permission" && item.Id == p.Network)
        await Reject(() => setup.InspectCleanup(layout, cleanupOptions, [], [retained]), "TCM-Network on network");
}
if ((await vm.Folder(connection, p, "Development", ct)).Id != unrelated.Id)
    throw new Exception("Unrelated namesake was removed");
Console.WriteLine("PASS full paths, moved ancestor rejection and preservation of unrelated same-name folder");
var reset = await setup.Review(layout);
if (reset.Root != null || reset.NewRoles.Length != 4 || reset.Targets.Any(t => t.Pool != null))
    throw new Exception("Incomplete environment cleanup");
Console.WriteLine("PASS reviewed legacy cleanup, retained deployment folder and repeat setup");
profiles = await setup.Apply(reset, "Test!1234-secret<&", _ => Task.CompletedTask);
await vm.CreateFolder(connection, profiles[0].Placement, "Occupied", ct);
await Reject(() => setup.Review(layout with { Resume = true }), "occupied");
var setupVc = new Govc(tools, connection, ct);
await setupVc.Run(["permissions.set", "-i", "-role", "ReadOnly", "-principal", preview.Principal, "-propagate=false", p.Network]);
await Reject(() => setup.Review(layout with { Resume = true, Template = layout.Template with { Folder = "Other", CreatePools = false } }), "conflicting direct permission");
Console.WriteLine("PASS local SSO, scoped roles, layout, interrupted setup, conflict rejection and idempotent handoff");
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
await vm.InspectMissingImport(connection, plan, node, ct);
var id = await vm.Import(connection, plan, node, ova, ct);
await Reject(() => vm.InspectMissingImport(connection, plan, node, ct), "matching VM exists");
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
var rule = await vm.InspectRule(connection, plan, "separate-demo", [node, second], ct) ?? throw new Exception("Missing rule");
await Reject(() => vm.InspectRule(connection, plan, "separate-demo", [node], ct), "membership");
await vm.CheckRuleAccess(connection, plan, ct);
await Reject(() => vm.RemoveRule(connection, plan, rule with { Uuid = Guid.NewGuid() }, [node, second], ct), "identity");
await Reject(() => vm.RemoveRule(connection, plan, rule with { Key = rule.Key + 1 }, [node, second], ct), "identity");
await vm.RemoveRule(connection, plan, rule, [node, second], ct);
if (await vm.InspectRule(connection, plan, rule.Name, [node, second], ct, rule) != null) throw new Exception("Rule still present");
await vm.Destroy(connection, plan, second, ct);
Console.WriteLine("PASS DRS separation, membership and identity drift, verified removal");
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

// Reproduce a five-node deployment scaled to seven inside an environment folder.
Environment.SetEnvironmentVariable("TALOS_MANAGER_VM_ROOT", null);
await vm.CreateFolder(connection, plan.Placement, "Scaled", ct);
var nested = await vm.Folder(connection, plan.Placement, "Scaled", ct);
var scaled = (plan with { Folder = nested, WorkerCount = 4 }).Target();
foreach (var role in new[] { "cp1", "cp2", "cp3", "w1", "w2", "w3", "w4" })
{
    var machine = new Node("expanded-12345678-" + role, role.StartsWith("cp"));
    var imported = machine with { Id = await vm.Import(connection, scaled, machine, ova, ct) };
    await vm.Configure(connection, scaled, imported, config, ct);
}
var top = (await vm.DiscoverClusters(connection, p, ct)).Single();
if (top.Warning != null || top.OriginalCount != 5 || top.Plan.WorkerCount != 4 || top.Plan.ControlCount != 3 ||
    top.Plan.Target().Placement != scaled.Placement || top.FolderPath?.EndsWith("/Team A/Scaled") != true)
    throw new Exception("Nested seven-node discovery failed. " + top.Warning);
var narrow = (await vm.DiscoverClusters(connection, plan.Placement, ct)).Single();
if (!top.Nodes.SequenceEqual(narrow.Nodes)) throw new Exception("Different machines under parent and child searches.");
if ((await vm.DiscoverClusters(connection, profiles[0].Placement, ct)).Length != 0)
    throw new Exception("Discovery escaped the selected folder.");
foreach (var machine in top.Nodes.Where(n => !n.Control && !n.Name.EndsWith("-w3")))
    await vm.Destroy(connection, scaled, machine, ct);
var reduced = (await vm.DiscoverClusters(connection, p, ct)).Single();
if (reduced.Warning != null || reduced.Plan.WorkerCount != 1 || reduced.Nodes.Length != 4)
    throw new Exception("Scale-in with a gap in worker numbers was rejected. " + reduced.Warning);
foreach (var machine in reduced.Nodes) await vm.Destroy(connection, scaled, machine, ct);
Console.WriteLine("PASS recursive recovery after scale-out and scale-in, path identity and sibling isolation.");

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

// The simulator tolerates property paths that strict collectors can reject.
sealed class StrictCollector(ITools inner, bool denyConfiguration = false, bool drsOff = false) : ITools
{
    public Task<Result> Run(string tool, string[] args, CancellationToken ct, Dictionary<string, string>? env = null,
        string? cwd = null, int seconds = 120, string? input = null)
    {
        if (drsOff && args is ["collect", "-json", _, "configurationEx"])
            return Task.FromResult(new Result(0, """[{"name":"configurationEx","val":{"drsConfig":{"enabled":false}}}]""", ""));
        if (args[0] == "collect" && (args.Contains("configurationEx.drsConfig.enabled") ||
            denyConfiguration && args.Contains("configurationEx")))
            return Task.FromResult(new Result(1, "", "InvalidProperty: private-fixture-value"));
        return inner.Run(tool, args, ct, env, cwd, seconds, input);
    }
}

// Keep the simulator's full VM folder grants. Only the pool receives the older role.
sealed class LegacyPoolRole(ITools inner) : ITools
{
    private int? poolRole;
    public async Task<Result> Run(string tool, string[] args, CancellationToken ct, Dictionary<string, string>? env = null,
        string? cwd = null, int seconds = 120, string? input = null)
    {
        if (args is ["collect", "-json", var id, "effectiveRole"] && id.StartsWith("ResourcePool:") && poolRole != null)
            return new Result(0, System.Text.Json.JsonSerializer.Serialize(new[] {
                new { name = "effectiveRole", val = new { _value = new[] { poolRole.Value } } }
            }), "");
        var result = await inner.Run(tool, args, ct, env, cwd, seconds, input);
        if (args[0] != "role.ls") return result;
        var roles = System.Text.Json.Nodes.JsonNode.Parse(result.Output)!.AsArray();
        var role = roles.Single(r => r!["name"]!.GetValue<string>() == "TCM-Compute")!;
        poolRole = role["roleId"]!.GetValue<int>();
        role["privilege"] = new System.Text.Json.Nodes.JsonArray("Resource.AssignVMToPool", "VApp.Import");
        return result with { Output = roles.ToJsonString() };
    }
}
