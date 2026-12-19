using System.Text.Json;
using Manager;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

internal static class AutoscalingChecks
{
    private static void Check(bool condition, string detail)
    {
        if (!condition) throw new Exception("Automatic worker scaling · " + detail);
    }

    private const string Pod = """
        {"metadata":{"uid":"00000000-0000-0000-0000-000000000001"},
         "spec":{"nodeSelector":{"workload":"runner"},"containers":[{"resources":{"requests":{"cpu":"250m","memory":"1Gi"}}}],
                 "tolerations":[{"key":"workload","value":"runner","effect":"NoSchedule"}]},
         "status":{"phase":"Pending","conditions":[{"type":"PodScheduled","status":"False","reason":"Unschedulable",
                 "message":"0/3 nodes are available: 1 Insufficient cpu, 2 node(s) didn't match Pod's node affinity/selector.",
                 "lastTransitionTime":"2024-01-01T00:00:00Z"}]}}
        """;

    private sealed class Probe : ITools
    {
        internal bool Timeout;
        internal int Calls;
        internal Func<Task>? BeforeReturn;
        public async Task<Result> Run(string tool, string[] args, CancellationToken ct, Dictionary<string, string>? env = null,
            string? cwd = null, int seconds = 120, string? input = null)
        {
            Calls++;
            Check(tool == "kubectl" && seconds <= 12 && args.Contains("--raw=/api/v1/pods?limit=100&fieldSelector=status.phase%3DPending") &&
                args.Contains("https://192.0.2.9:6443") && File.Exists(Path.Combine(cwd!, "kubeconfig")), "bounded query");
            if (Timeout) throw new ToolTimeout("sensitive-value");
            if (BeforeReturn != null) await BeforeReturn();
            return new(0, "{\"items\":[" + Pod + "]}", "");
        }
    }

    internal static async Task Run(string root)
    {
        var group = new WorkerGroup("runner", 1, 4, 8, 50, Taints: "workload=runner:NoSchedule");
        bool Match(string json, WorkerGroup? target = null)
        {
            using var pod = JsonDocument.Parse(json);
            return WorkerDemand.Match(pod.RootElement, target ?? group, DateTimeOffset.UtcNow) != null;
        }
        Check(Match(Pod) && Match(Pod.Replace("1Gi", "512Mi").Replace("Insufficient cpu", "Insufficient memory")), "resource demand");
        Check(!Match(Pod.Replace("1Gi", "9Gi")) && !Match(Pod.Replace("250m", "4100m")) &&
            !Match(Pod.Replace("Insufficient cpu", "Insufficient devices")) && !Match(Pod.Replace("tolerations", "other")) &&
            !Match(Pod.Replace("2024-", "2099-")) && !Match(Pod.Replace("nodeSelector", "affinity")) &&
            !Match(Pod.Replace("runner", "workers")) && !Match(Pod, group with { Name = "" }), "ineligible demand");
        Check(Match(Pod.Replace("nodeSelector", "unused"), group with { Name = "" }), "unselected default");
        var dir = Directory.CreateDirectory(Path.Combine(root, "autoscaling")).FullName;
        using var services = new ServiceCollection().AddDbContextFactory<Store>(o => o.UseSqlite($"Data Source={dir}/db")).BuildServiceProvider();
        var factory = services.GetRequiredService<IDbContextFactory<Store>>();
        var vault = new Vault(DataProtectionProvider.Create(new DirectoryInfo(dir + "/keys")));
        var probe = new Probe();
        WorkerAutoscaler Service() => new(factory, new Scratch(dir), vault, probe, NullLogger<WorkerAutoscaler>.Instance);
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        await WorkerPolicy.Initialize(db);
        await WorkerPolicy.Initialize(db);
        var plan = new Plan("scale", "192.0.2.9", new(), ControlCount: 1, WorkerCount: 1, Groups: [group]);
        var job = new Job
        {
            Name = plan.Name, Vip = plan.Vip, Plan = plan, Status = "Complete", BootstrapConfirmed = true,
            Updated = DateTime.UtcNow.AddMinutes(-10), Secrets = "sealed", Talosconfig = "sealed",
            Kubeconfig = vault.Seal("kubeconfig-1", "sensitive-value"),
            Nodes = Topology.Nodes(plan).Select((n, i) => n with { Id = $"vm-{i}", DiskIdentity = $"disk-{i}" }).ToArray()
        };
        db.Add(job);
        await db.SaveChangesAsync();
        await Service().Scan(job.Id, default);
        Check(probe.Calls == 0, "off by default");
        Task Enable(int limit = 3) => WorkerPolicy.Enable(db, job, "runner", limit, 15, job.Name, "operator", default);
        async Task Reject(int limit)
        {
            try { await Enable(limit); throw new Exception("Unsafe policy accepted"); }
            catch (SafeError) { }
        }
        await Reject(1);
        await Reject(25);
        await Reject(int.MaxValue);
        await Reject(int.MinValue);
        await Enable();
        await Reject(3);
        async Task<WorkerPolicy> Policy() => (await WorkerPolicy.Read(db, job.Id, default)).Single();
        Task Advance() => db.Database.ExecuteSqlRawAsync("UPDATE WorkerPolicies SET CheckedAt=unixepoch()-45");
        await Service().Scan(job.Id, default);
        Check((await Policy()).Candidate != null, "first observation cannot create VM");
        await Advance();
        probe.Timeout = true;
        await Service().Scan(job.Id, default);
        Check((await Policy()).Candidate == null && !(await Policy()).State.Contains("sensitive-value"), "timeout clears stale demand");
        probe.Timeout = false;
        await Service().Scan(job.Id, default);
        await Advance();
        probe.BeforeReturn = () => db.Database.ExecuteSqlRawAsync("DELETE FROM WorkerPolicies");
        await Service().Scan(job.Id, default);
        Check((await db.Jobs.AsNoTracking().SingleAsync()).Status == "Complete", "revoked during probe");
        probe.BeforeReturn = null;
        await Enable();
        await Service().Scan(job.Id, default);
        await Advance();
        await Service().Scan(job.Id, default);
        await Service().Scan(job.Id, default);
        await db.Entry(job).ReloadAsync();
        Check(job.Status == "Maintenance queued" && job.Plan.Maintenance?.Worker?.New?.Group == "runner" &&
            await db.AuditEvents.CountAsync(e => e.Actor == "system:autoscaler") == 1, "single durable group dispatch and audit");
        job.Status = "Complete";
        job.Plan = plan;
        await db.SaveChangesAsync();
        var beforeCooldown = probe.Calls;
        await Service().Scan(job.Id, default);
        Check((await Policy()).State.Contains("Cooling") && probe.Calls == beforeCooldown, "durable cooldown");
        await db.Database.ExecuteSqlRawAsync("UPDATE WorkerPolicies SET LastQueue=1");
        await Service().Scan(job.Id, default);
        Check((await Policy()).State.Contains("Previous pod"), "no repeated requests for same pod");
        await WorkerPolicy.Enable(db, job, "", 2, 15, job.Name, "operator", default);
        job.Nodes = job.Nodes.Where(n => n.Group == null).ToArray();
        job.Plan = plan with { Groups = [] };
        await db.SaveChangesAsync();
        Check((await Policy()).Pool == "" && await db.AuditEvents.AnyAsync(e => e.Action.Contains("Disabled scale-out")), "removed group policy revoked");
        Check(!Directory.EnumerateDirectories(dir, "talos-job-*").Any(), "scratch credentials removed");
        await Alerts.Initialize(db);
        await ManagerBackups.Initialize(db);
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE Sso (Id INTEGER PRIMARY KEY, Protected TEXT NOT NULL)");
        job.Secrets = vault.Seal("job-1", "sensitive-value");
        job.Talosconfig = vault.Seal("talosconfig-1", "sensitive-value");
        db.Add(new Admin { Hash = "unused" });
        await db.SaveChangesAsync();
        var restored = Path.Combine(dir, "recovered.db");
        await db.Database.ExecuteSqlAsync($"VACUUM INTO {restored}");
        await RecoveryKit.Sanitize(restored, vault, "");
        await using var copy = new Store(new DbContextOptionsBuilder<Store>().UseSqlite($"Data Source={restored}").Options);
        Check((await WorkerPolicy.Read(copy, job.Id, default)).Length == 0, "restore clears approvals");
        Console.WriteLine("PASS opt-in worker demand, selector and taint matching, budgets, timeout, revocation, restart, cooldown and audit");
    }
}
