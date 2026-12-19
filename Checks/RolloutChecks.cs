using Manager;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

internal static class RolloutChecks
{
    public static async Task Run(string root)
    {
        foreach (var scenario in new[] { "success", "guest-return", "guest-stop", "second-boot", "read-retry", "wrong-image", "earlier", "unhealthy", "post", "drift", "staged", "lost", "stop", "restart",
            "rollback", "failed-upgrade", "noentry", "reboot", "quorum", "drain", "lost-rollback", "interrupted", "cancel-rollback", "single" })
            await Case(Directory.CreateDirectory(Path.Combine(root, "upgrade-" + scenario)).FullName, scenario);
        Console.WriteLine("PASS rolling upgrade and rollback, partial recovery, boot history, health gates, version drift, restart, cancellation, ambiguity, redaction and credential retention");
    }

    private static void Check(bool condition)
    {
        if (!condition) throw new Exception("Unexpected rollout state");
    }

    private static async Task Case(string root, string scenario)
    {
        using var services = new ServiceCollection().AddDbContextFactory<Store>(o => o.UseSqlite($"Data Source={root}/db")).BuildServiceProvider();
        var factory = services.GetRequiredService<IDbContextFactory<Store>>();
        var fixture = new Fixture { Failure = scenario is "stop" or "restart" ? "interrupt" : scenario };
        var vault = new Vault(DataProtectionProvider.Create(new DirectoryInfo(root + "/keys")));
        Dispatcher Worker() => new(new Scratch(root), factory, vault, fixture, fixture, NullLogger<Dispatcher>.Instance);
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        var plan = new Plan("demo", "192.0.2.99", new(), TalosVersion: "v1.14.7", KubernetesVersion: "1.37.0");
        if (scenario == "single") plan = plan with { ControlCount = 1, WorkerCount = 0 };
        var nodes = Enumerable.Range(1, plan.ControlCount + plan.WorkerCount).Select(i => new Node("node-" + i, i <= plan.ControlCount, "vm-" + i, "192.0.2." + i, DiskIdentity: "disk-" + i)).ToArray();
        if (scenario == "earlier")
        {
            plan = plan with { TalosVersion = "v1.14.6" };
            foreach (var node in nodes) fixture.Versions[node.Name] = plan.TalosVersion;
        }
        db.Admins.Add(new Admin { Hash = "unused", Credentials = vault.Seal("vcenter", JsonSerializer.Serialize(new Connection("https://example.invalid", "user", "sensitive-value"))) });
        var seed = new Job
        {
            Name = plan.Name,
            Vip = plan.Vip,
            Plan = plan,
            Nodes = nodes,
            Status = "Complete",
            BootstrapConfirmed = true,
            Talosconfig = vault.Seal("talosconfig-1", "sensitive-value"),
            Kubeconfig = vault.Seal("kubeconfig-1", "sensitive-value"),
            Secrets = vault.Seal("job-1", "sensitive-value")
        };
        db.Add(seed);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        Task<Job> Read() => db.Jobs.AsNoTracking().SingleAsync();
        const string target = "v1.14.8";
        async Task Queue()
        {
            var job = await db.Jobs.SingleAsync();
            ConsoleService.PrepareUpgrade(job, await Read(), target, plan.Name, true);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }
        void Reject(Job job, string version = target, string name = "demo", bool backup = true)
        {
            try { ConsoleService.PrepareUpgrade(job, job, version, name, backup); }
            catch (SafeError) { return; }
            throw new Exception("Unsafe upgrade accepted");
        }
        if (scenario == "earlier")
        {
            Reject(await Read(), "v1.14.8");
            var current = await db.Jobs.SingleAsync();
            ConsoleService.PrepareUpgrade(current, await Read(), "v1.14.7", plan.Name, true);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            await Worker().Next(default);
            var upgraded = await Read();
            Check(upgraded.Status == "Complete" && upgraded.Plan.TalosVersion == "v1.14.7" && fixture.Upgrades.Count == nodes.Length);
            return;
        }
        Reject(await Read(), "latest");
        Reject(await Read(), "v1.14.7");
        Reject(await Read(), backup: false);
        Reject(await Read(), name: "another");
        var imported = await Read();
        imported.Plan = plan with { Imported = true };
        Reject(imported);
        void RejectRollback(Job job, bool risk = true, bool backup = true, string name = "demo")
        {
            try { ConsoleService.PrepareRollback(job, job, name, backup, risk); }
            catch (SafeError) { return; }
            throw new Exception("Unsafe rollback accepted");
        }
        async Task QueueRollback()
        {
            var job = await db.Jobs.SingleAsync();
            ConsoleService.PrepareRollback(job, await Read(), plan.Name, true, true);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
        }
        RejectRollback(await Read());
        if (scenario == "failed-upgrade") fixture.Failure = "post";
        await Queue();
        Reject(await Read());
        if (scenario == "drift") fixture.Versions["node-5"] = "v1.15.0";
        var worker = Worker();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var run = worker.Next(stop.Token);
        if (scenario == "guest-stop")
        {
            while (!(await Read()).Step.Contains("Retrying read-only checks")) await Task.Delay(20, stop.Token);
            await worker.Cancel(db, 1);
            await run;
            await Worker().Next(default);
            var interrupted = await Read();
            Check(interrupted.Status == "Upgrade paused" && interrupted.Plan.Upgrade is { Pending: "node-5", Verified: 4 });
            fixture.Failure = "";
            await Queue();
            await Worker().Next(default);
            var recovered = await Read();
            Check(recovered.Status == "Complete" && fixture.Upgrades.SequenceEqual(nodes.Select(n => n.Name)));
            return;
        }
        if (scenario is "stop" or "restart")
        {
            while (fixture.Upgrades.Count == 0) await Task.Delay(10, stop.Token);
            if (scenario == "stop") await worker.Cancel(db, 1);
            else stop.Cancel();
        }
        await run;
        if (scenario is "stop" or "restart") await Worker().Next(default);
        if (scenario is "rollback" or "failed-upgrade" or "noentry" or "reboot" or "quorum" or "drain" or "lost-rollback" or "interrupted" or "cancel-rollback" or "single")
        {
            var upgraded = await Read();
            Check(upgraded.Status == (scenario == "failed-upgrade" ? "Upgrade paused" : "Complete"));
            RejectRollback(upgraded, risk: false);
            RejectRollback(upgraded, backup: false);
            RejectRollback(upgraded, name: "another");
            if (scenario == "reboot") fixture.UnrelatedReboot = true;
            var review = await worker.InspectVersions(root, upgraded, upgraded.Nodes, default);
            Check((review.Blocked != null) == (scenario == "reboot"));
            await QueueRollback();
            RejectRollback(await Read());
            var rollbackWorker = Worker();
            if (scenario == "cancel-rollback") fixture.Failure = "interrupted";
            var rolling = rollbackWorker.Next(stop.Token);
            if (scenario is "interrupted" or "cancel-rollback")
            {
                while (fixture.Rollbacks.Count == 0) await Task.Delay(10, stop.Token);
                if (scenario == "interrupted") stop.Cancel();
                else await rollbackWorker.Cancel(db, 1);
            }
            await rolling;
            if (scenario is "interrupted" or "cancel-rollback") await Worker().Next(default);
            if (scenario is "reboot" or "quorum" or "drain" or "noentry" or "lost-rollback" or "interrupted" or "cancel-rollback")
            {
                var paused = await Read();
                Check(paused.Status == "Rollback paused" && !paused.CanDestroy && !paused.Journal.Contains("sensitive-value"));
                if (scenario is "reboot" or "quorum" or "drain")
                {
                    Check(fixture.Rollbacks.Count == 0);
                    return;
                }
                fixture.Failure = "";
                await QueueRollback();
                await Worker().Next(default);
                if (scenario != "lost-rollback")
                {
                    Check((await Read()).Status == "Rollback paused" && fixture.Rollbacks.Count == 1);
                    return;
                }
            }
            var restored = await Read();
            Check(restored.Status == "Complete" && restored.Plan.TalosVersion == plan.TalosVersion && restored.Plan.Upgrade == null);
            Check(restored.Plan.TalosHistory is [{ Rollback: false }, { Rollback: true }]);
            Check(fixture.Rollbacks.SequenceEqual(fixture.Upgrades.AsEnumerable().Reverse()));
            Check(fixture.Drains.SequenceEqual(fixture.Rollbacks) && fixture.Restored.SequenceEqual(fixture.Rollbacks));
            Check(restored.Kubeconfig == seed.Kubeconfig && restored.Talosconfig == seed.Talosconfig && restored.Secrets == seed.Secrets);
            RejectRollback(restored);
            return;
        }
        if (scenario == "second-boot")
        {
            var paused = await Read();
            Check(paused.Status == "Upgrade paused" && paused.Error!.Contains("rebooted again"));
            await Queue();
            await Worker().Next(default);
            var retry = await Read();
            Check(retry.Status == "Upgrade paused" && retry.Error!.Contains("boot checkpoint") && fixture.Upgrades.Count == 1);
            return;
        }
        if (scenario == "guest-return")
        {
            var recovered = await Read();
            Check(recovered.Nodes[4] is { Ip: "192.0.2.55", PreviousIp: "192.0.2.5" });
            Check(recovered.History.Count(line => line.Contains("Retrying read-only checks")) == 1);
        }
        else if (scenario == "read-retry")
            Check((await Read()).History.Count(line => line.Contains("Retrying read-only checks")) == 2);
        else if (scenario != "success")
        {
            var paused = await Read();
            Check(paused.Status == "Upgrade paused" && !paused.CanDestroy && !paused.Journal.Contains("sensitive-value"));
            Check(fixture.Upgrades.Count == (scenario is "unhealthy" or "drift" ? 0 : 1));
            if (scenario == "wrong-image") Check(!paused.Journal.Contains("Retrying read-only checks"));
            fixture.Failure = "";
            if (scenario == "drift") fixture.Versions.Clear();
            if (scenario is "staged" or "stop" or "restart")
            {
                await Queue();
                await Worker().Next(default);
                Check((await Read()).Status == "Upgrade paused" && fixture.Upgrades.Count == 1);
                // Operator independently confirms and finishes the interrupted node.
                fixture.Versions["node-1"] = target;
            }
            await Queue();
            await Worker().Next(default);
        }
        var final = await Read();
        Check(final.Status == "Complete" && final.Plan with { TalosHistory = null } == (plan with { TalosVersion = target }) && final.CanDestroy);
        Check(fixture.Upgrades.SequenceEqual(nodes.Select(n => n.Name)) && fixture.HealthChecks >= 6);
        Check(final.Secrets == seed.Secrets && final.Talosconfig == seed.Talosconfig && final.Kubeconfig == seed.Kubeconfig);
        Check(!Directory.EnumerateDirectories(root, "talos-job-*").Any());
        Reject(final);
    }
}
