using Manager;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

sealed partial class Fixture : ISeparation
{
    public int RuleWrites;
    public bool RulePresent;
    public int RuleDeletes;
    private readonly Guid ruleUuid = Guid.NewGuid();
    public Task<DrsRule?> InspectRule(Connection c, Plan p, string name, Node[] members, CancellationToken ct, DrsRule? expected = null)
    {
        if (Failure == "drift" && expected != null) throw new SafeError("Changed identity");
        return Task.FromResult(RulePresent ? new DrsRule(name, p.Placement.Compute, 1, ruleUuid, members.Select(n => n.Id!).ToArray()) : null);
    }
    public Task CheckRuleAccess(Connection c, Plan p, CancellationToken ct) =>
        Failure == "denied" ? throw new SafeError("Missing privilege") : Task.CompletedTask;
    public Task RemoveRule(Connection c, Plan p, DrsRule rule, Node[] members, CancellationToken ct)
    {
        if (!RulePresent || ++RuleDeletes != 1 || rule.Uuid != ruleUuid || members.Any(n => !Vms.ContainsKey(n.Name)))
            throw new Exception("Unsafe DRS deletion");
        if (Failure == "unknown") throw new TimeoutException();
        RulePresent = false;
        if (Failure == "lost") throw new TimeoutException();
        return Task.CompletedTask;
    }
    public Task Separate(Connection c, Plan p, string name, Node[] members, CancellationToken ct)
    {
        if (members.Any(n => n.DiskIdentity == null) || (p.SeparateControls
            ? members.Length != 3 || members.Any(n => !n.Control)
            : members.Length != 2 || members.Any(n => n.Group != "runner")))
            throw new Exception("Unexpected rule members");
        RuleWrites++;
        if (Failure == "rule") throw new TimeoutException();
        RulePresent = true;
        return Task.CompletedTask;
    }
}

static class TopologyChecks
{
    public static async Task Run(string root)
    {
        var group = new WorkerGroup("runner", 2, 8, 16, 100, "env=test", "workload=runner:NoSchedule", "pool", "storage", "network", "folder", true);
        var single = new Plan("demo", "192.0.2.99", new(), ControlCount: 1, WorkerCount: 0, ScheduleControls: true);
        var compact = single with { ControlCount = 3 };
        var grouped = compact with { Groups = [group], ScheduleControls = false, WorkerCount = 1 };
        if (!compact.LayoutHelp().StartsWith("Compact · 3 combined nodes") || !compact.LayoutHelp().Contains("no separate worker VMs") ||
            !(compact with { Imported = true }).LayoutHelp().StartsWith("3 control planes · 0 workers. Import identifies VM roles."))
            throw new Exception("Cluster help confused observed roles with recorded scheduling intent.");
        if (single.LayoutSummary() != "Sandbox · 1 combined node" || compact.LayoutSummary() != "Compact · 3 combined nodes" ||
            (single with { WorkerCount = 1, ScheduleControls = false }).LayoutSummary() != "Development · 1 control plane · 1 worker" ||
            (single with { Imported = true }).LayoutSummary() != "1 control plane · 0 workers" ||
            (compact with { Groups = [group], ScheduleControls = false }).LayoutSummary() != "Custom · 3 control planes · 2 workers")
            throw new Exception("Node plan misidentified the topology.");
        foreach (var invalid in new[] { single with { ScheduleControls=false }, grouped with { WorkerCount = 0 }, single with { ControlCount=2 },
            grouped with { Groups=[group,group] }, grouped with { Groups=[group with { Name="../x" }] },
            grouped with { Groups=[group with { Labels="wrong" }] }, grouped with { Groups=[group with { Taints="missing=effect" }] } })
        {
            try { Topology.Validate(invalid); throw new Exception("Invalid topology accepted"); }
            catch (SafeError) { }
        }
        foreach (var scenario in new[] { "single", "compact", "controls", "rule", "normal", "denied", "drift", "lost", "unknown", "absent" })
        {
            var plan = scenario switch
            {
                "single" => single,
                "compact" => compact,
                "controls" => compact with { SeparateControls = true },
                _ => grouped
            };
            var path = Directory.CreateDirectory(Path.Combine(root, "shape-" + scenario)).FullName;
            using var provider = new ServiceCollection().AddDbContextFactory<Store>(o => o.UseSqlite($"Data Source={path}/db")).BuildServiceProvider();
            var factory = provider.GetRequiredService<IDbContextFactory<Store>>();
            var vault = new Vault(DataProtectionProvider.Create(new DirectoryInfo(path + "/keys")));
            var fixture = new Fixture { Failure = scenario == "rule" ? "rule" : "" };
            var worker = new Dispatcher(new(path), factory, vault, fixture, fixture, NullLogger<Dispatcher>.Instance);
            await using var db = factory.CreateDbContext();
            await db.Database.EnsureCreatedAsync();
            db.Add(new Admin { Hash = "test", Credentials = vault.Seal("vcenter", JsonSerializer.Serialize(new Connection("https://example.invalid", "user", "test"))) });
            db.Add(new Job { Name = plan.Name, Vip = plan.Vip, Plan = plan, Nodes = Topology.Nodes(plan) });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            Task<Job> Read() => db.Jobs.AsNoTracking().SingleAsync();
            await worker.Next(default);
            if (scenario == "rule")
            {
                var paused = await Read();
                var node = paused.Nodes.Last();
                if (paused.Status != "Paused" || fixture.RuleWrites != 1 || paused.Plan.Cpu(node) != 8 || paused.Plan.DiskSize(node) != 100 ||
                    paused.Plan.ForNode(node).Pool != "pool" || node.Group != "runner") throw new Exception("Group placement or sizing");
                foreach (bool found in new[] { false, true })
                {
                    fixture.RulePresent = found;
                    await db.Jobs.ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, "Queued"));
                    await worker.Next(default);
                    if (fixture.RuleWrites != 1) throw new Exception("Repeated DRS mutation");
                }
            }
            var complete = await Read();
            if (complete.Status != "Complete" || complete.Nodes.Length != plan.ControlCount + plan.TotalWorkers || fixture.Bootstraps != 1)
                throw new Exception("Topology deployment failed: " + complete.Error);
            var owns = plan.SeparateControls || plan.Groups != null && scenario != "rule";
            if ((complete.Plan.OwnedRules?.Length == 1) != owns) throw new Exception("Incorrect DRS ownership");
            async Task<Job> Teardown()
            {
                await db.Jobs.ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, "Teardown queued"));
                await worker.Next(default);
                return await Read();
            }
            fixture.Failure = scenario;
            if (scenario == "absent") fixture.RulePresent = false;
            var result = await Teardown();
            if (scenario is "denied" or "drift" or "lost" or "unknown")
            {
                var submitted = scenario is "lost" or "unknown";
                if (result.Status != "Teardown paused" || fixture.Vms.Count != complete.Nodes.Length ||
                    result.Plan.OwnedRules!.Single().Removing != submitted || fixture.RuleDeletes != (submitted ? 1 : 0))
                    throw new Exception("Unsafe teardown during " + scenario);
                fixture.Failure = "";
                if (scenario == "unknown")
                {
                    if ((await Teardown()).Status != "Teardown paused" || fixture.RuleDeletes != 1)
                        throw new Exception("Blind DRS deletion retry");
                    fixture.RulePresent = false;
                }
                result = await Teardown();
            }
            if (result.Status != "Destroyed" || fixture.Vms.Count != 0 ||
                fixture.RuleDeletes != (owns && scenario != "absent" ? 1 : 0) ||
                fixture.RulePresent != (scenario == "rule") || owns && !result.Plan.OwnedRules!.Single().Removed)
                throw new Exception("Topology teardown failed: " + scenario + " " + result.Error);
        }
        Console.WriteLine("PASS sandbox, compact and named worker clusters, DRS ownership, permission denial, drift, interrupted removal and teardown");
    }
}
