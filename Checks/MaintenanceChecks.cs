using Manager;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

internal static class MaintenanceChecks
{
    internal static async Task Seed(string root, Fixture fixture, bool imported = false)
    {
        await MachineChecks.Seed(root, true);
        var vault = new Vault(DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(root, "keys")),
            options => options.SetApplicationName("TalosManager")));
        await using var db = new Store(new DbContextOptionsBuilder<Store>().UseSqlite($"Data Source={root}/manager.db").Options);
        var job = await db.Jobs.SingleAsync();
        job.Plan = job.Plan with { Imported = imported, TalosVersion = "v1.14.7", KubernetesVersion = "1.37.0" };
        job.Secrets = vault.Seal("job-1", "sensitive-value");
        await db.SaveChangesAsync();
        await FleetHealth.Initialize(db);
        var hour = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 3600 * 3600;
        var now = DateTime.UtcNow;
        var observed = new ClusterObservation(now, new(now, "Ready", new() { ["demo-cp1"] = "Not ready" }, 1),
            null, null, null, null, null, null, null, null, null);
        await FleetHealth.Record(db, job, observed, hour, default);
        await FleetHealth.Record(db, job, observed with
        {
            Readiness = new(now, "Ready", new() { ["demo-cp1"] = "Ready" }, 1)
        }, hour + 1, default);
        await ManagerBackups.Initialize(db);
        var settings = new BackupSettings { Bucket = "example-backups", Access = "example", Secret = "synthetic" }.Prepare(new());
        await ManagerBackups.Save(db, vault, settings);
        const long stamp = 1770000000;
        var key = $"{settings.Root}/etcd/{job.Id}/{stamp}-{Guid.NewGuid():N}.snapshot";
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO EtcdCopies(Stream,JobId,Stamp,ObjectKey,Result)
            VALUES({settings.Stream},{job.Id},{stamp},{key},'Running')
            """);
        var bytes = BackupChecks.SnapshotBytes();
        await EtcdRecovery.Record(db, settings, job, key, bytes.Length, System.Security.Cryptography.SHA256.HashData(bytes), default);
        fixture.Vms["demo-cp1"] = "vm-1";
        fixture.Imports = 1;
        fixture.Failure = "";
    }

    public static async Task Run(string root)
    {
        foreach (var scenario in new[] { "success", "rotate", "unchanged", "lost", "dry", "verify", "restart", "stop", "batch", "add", "remove", "replace", "offline", "timeout", "absent", "delete", "destroy" })
            await Case(Directory.CreateDirectory(Path.Combine(root, "maint-" + scenario)).FullName, scenario);
        Console.WriteLine("PASS scheduling, reboot identity, cancellation, restart, Kubernetes patch verification, credential rotation, scale, replacement and redaction");
    }

    private static void Check(bool condition)
    {
        if (!condition) throw new Exception("Unexpected maintenance state");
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
        async Task Queue(MaintenanceAction action, WorkerScale? scale = null)
        {
            var job = await db.Jobs.SingleAsync();
            var vm = action is MaintenanceAction.UpgradeKubernetes or MaintenanceAction.AddWorker or MaintenanceAction.RotateClients ? null : "node-5";
            var confirm = action is MaintenanceAction.ReplaceWorker or MaintenanceAction.RemoveWorker ? $"DELETE {vm}" : vm ?? job.Name;
            var reviewed = await Read();
            ConsoleService.PrepareMaintenance(job, reviewed, action, vm, confirm, true, scale: scale);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            try { ConsoleService.PrepareMaintenance(await Read(), reviewed, action, vm, confirm, true, scale: scale); }
            catch (SafeError) { return; }
            throw new Exception("Stale request was accepted");
        }
        async Task Run(MaintenanceAction action)
        {
            await Queue(action);
            Check(await Worker().Next(default));
            var current = await Read();
            Check(current.Status == "Complete" && current.Plan.Maintenance == null);
        }
        if (scenario == "batch")
        {
            foreach (var n in nodes) fixture.Vms[n.Name] = n.Id!;
            fixture.Imports = nodes.Length;
            var runner = new WorkerGroup("runner", 3, 8, 16, 100, Taints: "workload=runner:NoSchedule", Pool: "ResourcePool:build");
            foreach (var invalid in new WorkerScale[] { new("missing", 1), new(null, 0), new(null, 21),
                new("runner", 3, runner with { SeparateHosts = true }), new("runner", 1, runner) })
            {
                try { await Queue(MaintenanceAction.AddWorker, invalid); }
                catch (SafeError) { continue; }
                throw new Exception("Invalid group accepted");
            }
            await Queue(MaintenanceAction.AddWorker, new("runner", 3, runner));
            var batch = (await Read()).Plan.Maintenance!.Worker!;
            var names = new[] { batch.New!.Name }.Concat(batch.Remaining!.Select(n => n.Name)).ToArray();
            Check(names.Distinct().Count() == 3);
            await Worker().Next(default);
            var batchPaused = await Read();
            Check(batchPaused.Status == "Maintenance paused" && batchPaused.Plan.Groups!.Single().Count == 1 &&
                batchPaused.Nodes.Last().Name == names[0] && batchPaused.Plan.Maintenance?.Worker?.New?.Name == names[1] &&
                batchPaused.Plan.Maintenance?.Worker?.Completed == 1 && batchPaused.Plan.Maintenance.Phase == MaintenancePhase.Importing &&
                !batchPaused.Error!.Contains("sensitive-value"));
            await Queue(MaintenanceAction.AddWorker);
            await Worker().Next(default);
            var result = await Read();
            Check(result.Status == "Complete" && fixture.Imports == 8 && fixture.BatchSizes.SequenceEqual([3, 2, 1]));
            Check(result.Nodes.Take(nodes.Length).Select(n => n.Id).SequenceEqual(nodes.Select(n => n.Id)));
            Check(result.Plan.Groups!.Single() == runner && result.Plan.WorkerCount == 2 &&
                result.Nodes.Where(n => n.Group == "runner").Select(n => n.Name).SequenceEqual(names));
            Check(result.Secrets == seed.Secrets && fixture.Generations == 0 && fixture.Bootstraps == 0);
            await Queue(MaintenanceAction.AddWorker, new("runner", 2));
            await Worker().Next(default);
            var resized = await Read();
            Check(resized.Status == "Complete" && resized.Plan.Groups!.Single().Count == 5 && resized.Plan.WorkerCount == 2);
            var victim = resized.Nodes.Last();
            var current = await db.Jobs.SingleAsync();
            ConsoleService.PrepareMaintenance(current, resized, MaintenanceAction.RemoveWorker, victim.Name, $"DELETE {victim.Name}", true);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            await Worker().Next(default);
            var smaller = await Read();
            Check(smaller.Status == "Complete" && smaller.Plan.Groups!.Single().Count == 4 && !fixture.Vms.ContainsKey(victim.Name));
            Console.WriteLine("PASS worker group creation, sizing, placement, batch capacity, ambiguous second import, restart, resize and targeted removal");
            return;
        }
        if (scenario is "rotate" or "unchanged")
        {
            if (scenario == "rotate")
            {
                var current = await db.Jobs.SingleAsync();
                current.Kubeconfig = vault.Seal("kubeconfig-1", "old-kube");
                current.Talosconfig = vault.Seal("talosconfig-1", "old-talos");
                await db.SaveChangesAsync();
                db.ChangeTracker.Clear();
            }
            var before = await Read();
            await Queue(MaintenanceAction.RotateClients);
            await Worker().Next(default);
            var result = await Read();
            Check(before.Secrets == result.Secrets && fixture.Generations == 0 && fixture.Bootstraps == 0);
            if (scenario == "rotate")
            {
                Check(result.Status == "Complete" && result.Generated != null);
                Check(vault.Open("talosconfig-1", result.Talosconfig!) == "sensitive-value");
                Check(vault.Open("kubeconfig-1", result.Kubeconfig!) == "sensitive-value");
            }
            else Check(result.Status == "Maintenance paused" && before.Talosconfig == result.Talosconfig && before.Kubeconfig == result.Kubeconfig);
            return;
        }
        if (scenario is "add" or "remove" or "replace" or "offline" or "timeout" or "absent" or "delete" or "destroy")
        {
            foreach (var node in nodes) fixture.Vms[node.Name] = node.Id!;
            fixture.Imports = nodes.Length;
            var change = scenario switch
            {
                "add" => MaintenanceAction.AddWorker,
                "remove" => MaintenanceAction.RemoveWorker,
                _ => MaintenanceAction.ReplaceWorker
            };
            await Queue(change);
            Check(await Worker().Next(default));
            if (scenario is "timeout" or "absent" or "delete" or "destroy")
            {
                var pending = await Read();
                Check(pending.Status == "Maintenance paused" && !pending.Error!.Contains("sensitive-value"));
                fixture.Failure = "";
                await Queue(change);
                Check(await Worker().Next(default));
                if (scenario == "absent")
                {
                    Check((await Read()).Status == "Maintenance paused" && fixture.Imports == 6 && fixture.Vms.Count == 5);
                    return;
                }
            }
            var result = await Read();
            if (result.Status != "Complete") throw new Exception(scenario + " · " + result.Error);
            int expected = scenario == "add" ? 6 : scenario == "remove" ? 4 : 5;
            Check(fixture.Imports == (scenario == "remove" ? 5 : 6));
            Check(fixture.Vms.Count == expected && result.Nodes.Length == expected && result.Plan.TotalWorkers == expected - 3);
            Check(result.Nodes.All(n => fixture.Vms[n.Name] == n.Id));
            Check(fixture.RemovedNodes == (scenario == "add" ? 0 : 1) && fixture.Bootstraps == 0 && fixture.Generations == 0);
            return;
        }
        if (scenario == "success")
        {
            await Run(MaintenanceAction.Cordon);
            Check(fixture.Cordoned);
            await Run(MaintenanceAction.Drain);
            await Run(MaintenanceAction.Reboot);
            Check(fixture.Cordoned && fixture.Reboots == 1);
            await Run(MaintenanceAction.Uncordon);
            Check(!fixture.Cordoned);
            await Run(MaintenanceAction.UpgradeKubernetes);
            var finished = await Read();
            Check(finished.Plan.KubernetesVersion == "1.37.1" && fixture.Applied == 1);
            Check(finished.History.Any(line => line.Contains("API server · node-3 · Updated · 3/3 confirmed")));
            Check(!finished.Journal.Contains("sensitive-value"));
            return;
        }
        var patch = scenario is "dry" or "verify";
        var action = patch ? MaintenanceAction.UpgradeKubernetes : MaintenanceAction.Reboot;
        await Queue(action);
        var worker = Worker();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var run = worker.Next(stop.Token);
        if (scenario is "restart" or "stop")
        {
            while (fixture.Reboots == 0) await Task.Delay(10, stop.Token);
            if (scenario == "stop") await worker.StopMaintenance(db, await Read());
            else stop.Cancel();
        }
        await run;
        await Worker().Next(default);
        var paused = await Read();
        Check(paused.Status == "Maintenance paused" && !paused.Error!.Contains("sensitive-value"));
        if (scenario == "verify") Check(paused.Plan.Maintenance?.Progress?.Component == "Verification" &&
            paused.Plan.KubernetesVersion == "1.37.0");
        if (patch) Check(fixture.Applied == (scenario == "dry" ? 0 : 1));
        else
        {
            await Queue(action);
            await Worker().Next(default);
            Check((await Read()).Status == "Maintenance paused" && fixture.Reboots == 1);
            fixture.UnrelatedReboot = true;
        }
        fixture.Failure = "";
        await Run(action);
        Check(patch ? fixture.Applied == 1 : fixture.Reboots == 1 && !fixture.Cordoned);
    }
}

sealed partial class Fixture : IMaintenance, IWorkerIdentity
{
    internal bool Cordoned;
    private string? scheduledNode;
    internal int Reboots, Applied;

    internal int RemovedNodes;
    internal bool NodeGone;
    public Task<Guid?> OfflineUuid(Connection connection, Plan plan, Node worker, CancellationToken ct) =>
        Task.FromResult<Guid?>(Failure == "offline" ? new Guid(3, 1, 2, new byte[8]) : null);
    public Task<bool> NodeExists(string dir, Plan plan, KubernetesIdentity identity, CancellationToken ct) =>
        Task.FromResult(!NodeGone);
    public Task DeleteNode(string dir, Plan plan, KubernetesIdentity identity, CancellationToken ct)
    {
        if (Vms.ContainsKey(identity.Name)) throw new Exception("Attempted Kubernetes removal before fencing");
        NodeGone = true;
        RemovedNodes++;
        if (Failure == "delete") throw new TimeoutException("sensitive-value");
        return Task.CompletedTask;
    }

    public async Task<MaintenanceReport> Inspect(string dir, Plan plan, Node[] nodes, CancellationToken ct, OfflineWorker? offline = null)
    {
        var version = Applied == 0 ? plan.KubernetesVersion : "1.37.1";
        return new(version, await Task.WhenAll(nodes.Select(async node =>
            new MaintenanceNode(node.Name, new(node.Name, node.Id!), await Boot(dir, node, nodes, ct), version,
                node.Name == scheduledNode && Cordoned || Drains.Contains(node.Name) && !Restored.Contains(node.Name)))));
    }

    public Task VerifyComponents(string dir, Plan plan, Node[] nodes, MaintenanceReport report, string[] allowed, CancellationToken ct)
    {
        if (!allowed.Contains(report.Server) || Failure == "verify" && Applied > 0) throw new SafeError("Components not ready.");
        return Task.CompletedTask;
    }

    public async Task UpgradeKubernetes(string dir, Plan plan, Node[] nodes, string target, bool dryRun, CancellationToken ct, Func<KubernetesProgress, Task>? progress = null)
    {
        if (dryRun && Failure == "dry") throw new SafeError("Dry run failed.");
        if (dryRun) return;
        Applied++;
        var tracker = new KubernetesRollout(nodes, target);
        async Task Emit(string line)
        {
            if (tracker.Read(line) is { } update) await progress!(update);
        }
        await Emit($" > \"{nodes[0].Ip}\": pre-pulling sensitive-value");
        await Emit($"updating \"kube-apiserver\" to version \"{target}\"");
        foreach (var node in nodes.Where(n => n.Control))
        {
            await Emit($" > \"{node.Ip}\": starting update");
            await Emit($" > \"{node.Ip}\": waiting for kube-apiserver pod update");
            if (UpgradeDelay > 0) await Task.Delay(UpgradeDelay * 4, ct);
            await Emit($" < \"{node.Ip}\": successfully updated");
        }
        await Emit("updating manifests");
    }

    public Task Schedule(string dir, Plan plan, KubernetesIdentity identity, bool enable, CancellationToken ct)
    {
        Cordoned = !enable;
        scheduledNode = identity.Name;
        if (enable) Restored.Add(identity.Name);
        return Task.CompletedTask;
    }

    public Task<bool> Drained(string dir, Plan plan, KubernetesIdentity identity, CancellationToken ct) =>
        Task.FromResult(Failure == "offline" || Drains.Contains(identity.Name));

    public async Task Reboot(string dir, Node node, Node[] nodes, CancellationToken ct)
    {
        Reboots++;
        if (Failure == "interrupt") await Task.Delay(Timeout.Infinite, ct);
        if (Failure == "lost") throw new TimeoutException("sensitive-value");
        UnrelatedReboot = true;
    }
}
