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
    public Task<bool> HasRule(Connection c, Plan p, string name, Node[] members, CancellationToken ct)
        => Task.FromResult(RulePresent);
    public Task Separate(Connection c, Plan p, string name, Node[] members, CancellationToken ct)
    {
        if (members.Length != 2 || members.Any(n => n.Group != "runner" || n.DiskIdentity == null))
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
        foreach (var plan in new[] { single, compact, grouped })
        {
            var path = Directory.CreateDirectory(Path.Combine(root, "shape-" + (plan.ControlCount + plan.TotalWorkers))).FullName;
            using var provider = new ServiceCollection().AddDbContextFactory<Store>(o => o.UseSqlite($"Data Source={path}/db")).BuildServiceProvider();
            var factory = provider.GetRequiredService<IDbContextFactory<Store>>();
            var vault = new Vault(DataProtectionProvider.Create(new DirectoryInfo(path + "/keys")));
            var fixture = new Fixture { Failure = "rule" };
            var worker = new Dispatcher(new(path), factory, vault, fixture, fixture, NullLogger<Dispatcher>.Instance);
            await using var db = factory.CreateDbContext();
            await db.Database.EnsureCreatedAsync();
            db.Add(new Admin { Hash = "test", Credentials = vault.Seal("vcenter", JsonSerializer.Serialize(new Connection("https://example.invalid", "user", "test"))) });
            db.Add(new Job { Name = plan.Name, Vip = plan.Vip, Plan = plan, Nodes = Topology.Nodes(plan) });
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            Task<Job> Read() => db.Jobs.AsNoTracking().SingleAsync();
            await worker.Next(default);
            if (plan.Groups != null)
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
            await db.Jobs.ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, "Teardown queued"));
            await worker.Next(default);
            if ((await Read()).Status != "Destroyed" || fixture.Vms.Count != 0) throw new Exception("Topology teardown failed");
        }
        Console.WriteLine("PASS sandbox, compact and named worker clusters, uncertain DRS reconciliation, sizing and teardown");
    }
}
