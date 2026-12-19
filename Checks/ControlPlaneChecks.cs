using System.Text.Json;
using Manager;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

internal static class ControlPlaneChecks
{
    internal static async Task Run(string root)
    {
        VerifyParsers();
        foreach (var scenario in new[] { "expand", "shrink", "timeout", "reset-loss", "no-backup", "stale", "quorum", "membership", "still-on", "destroy" })
            await Case(Directory.CreateDirectory(Path.Combine(root, "control-" + scenario)).FullName, scenario);
        Console.WriteLine("PASS control-plane expansion and retirement, snapshot and voter gates, VM fencing, ambiguous import, reset and deletion");
    }

    private static void VerifyParsers()
    {
        Node[] controls = [new("cp1", true, Ip: "192.0.2.1"), new("cp2", true, Ip: "192.0.2.2")];
        const string status = """
            NODE   MEMBER   DB SIZE   IN USE   LEADER   RAFT INDEX   RAFT TERM   RAFT APPLIED INDEX   LEARNER   PROTOCOL   STORAGE   ERRORS
            192.0.2.1   aa   15 MB   10 MB (66.67%)   aa   9   4   9   false   3.6.0   3.6.0
            192.0.2.2   bb   15 MB   10 MB (66.67%)   aa   9   4   9   false   3.6.0   3.6.0
            """;
        const string all = """
            NODE   ID   HOSTNAME   PEER URLS   CLIENT URLS   LEARNER
            192.0.2.1   aa   cp1   https://192.0.2.1:2380   https://192.0.2.1:2379   false
            192.0.2.1   bb   cp2   https://192.0.2.2:2380   https://192.0.2.2:2379   false
            192.0.2.2   aa   cp1   https://192.0.2.1:2380   https://192.0.2.1:2379   false
            192.0.2.2   bb   cp2   https://192.0.2.2:2380   https://192.0.2.2:2379   false
            """;
        if (TalosEngine.VerifyVoters(controls, status, all).Leader != "cp1") throw new Exception("Expected an elected leader");
        foreach (var reply in new[] { "", all.Replace("false", "true"), all.Replace("bb", "cc"), all + "\n" + all })
        {
            try { TalosEngine.VerifyVoters(controls, status, reply); }
            catch (SafeError) { continue; }
            throw new Exception("Unconfirmed etcd membership accepted");
        }
    }

    private static async Task Case(string root, string scenario)
    {
        using var services = new ServiceCollection().AddDbContextFactory<Store>(o => o.UseSqlite($"Data Source={root}/db")).BuildServiceProvider();
        var factory = services.GetRequiredService<IDbContextFactory<Store>>();
        var fixture = new Fixture { Failure = scenario };
        var vault = new Vault(DataProtectionProvider.Create(new DirectoryInfo(root + "/keys")));
        Dispatcher Worker() => new(new Scratch(root), factory, vault, fixture, fixture, NullLogger<Dispatcher>.Instance);
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        await ManagerBackups.Initialize(db);
        var expand = scenario is "expand" or "timeout";
        var action = expand ? MaintenanceAction.ExpandControlPlane : MaintenanceAction.ShrinkControlPlane;
        var plan = new Plan("demo", "192.0.2.99", new(), TalosVersion: "v1.14.7", ControlCount: expand ? 1 : 3, WorkerCount: 0, ScheduleControls: true);
        var nodes = Enumerable.Range(1, plan.ControlCount).Select(i => new Node($"demo-cp{i}", true, $"vm-{i}", $"192.0.2.{i}", DiskIdentity: $"disk-{i}")).ToArray();
        foreach (var n in nodes) fixture.Vms[n.Name] = n.Id!;
        fixture.Imports = nodes.Length;
        db.Admins.Add(new Admin { Hash = "unused", Credentials = vault.Seal("vcenter", JsonSerializer.Serialize(new Connection("https://example.invalid", "user", "sensitive-value"))) });
        var seed = new Job
        {
            Name = plan.Name, Vip = plan.Vip, Plan = plan, Nodes = nodes, Status = "Complete", BootstrapConfirmed = true,
            Talosconfig = vault.Seal("talosconfig-1", "old-config"), Kubeconfig = vault.Seal("kubeconfig-1", "old-config"),
            Secrets = vault.Seal("job-1", "sensitive-value")
        };
        db.Add(seed);
        await db.SaveChangesAsync();
        var settings = new BackupSettings { Bucket = "example-backups", Access = "example", Secret = "synthetic" }.Prepare(new());
        await ManagerBackups.Save(db, vault, settings);
        if (scenario != "no-backup")
        {
            var stamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - (scenario == "stale" ? 86460 : 60);
            var key = $"{settings.Root}/etcd/{seed.Id}/{stamp}-{Guid.NewGuid():N}.snapshot";
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO EtcdCopies(Stream,JobId,Stamp,ObjectKey,Result)
                VALUES({settings.Stream},{seed.Id},{stamp},{key},'Running')
                """);
            var bytes = BackupChecks.SnapshotBytes();
            await EtcdRecovery.Record(db, settings, seed, key, bytes.Length, System.Security.Cryptography.SHA256.HashData(bytes), default);
        }
        db.ChangeTracker.Clear();
        Task<Job> Read() => db.Jobs.AsNoTracking().SingleAsync();
        async Task<Job> Run()
        {
            var job = await db.Jobs.SingleAsync();
            var reviewed = await Read();
            var phrase = expand ? "EXPAND demo" : "DELETE demo-cp3 demo-cp2";
            ConsoleService.PrepareMaintenance(job, reviewed, action, null, phrase, true);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            await Worker().Next(default);
            return await Read();
        }
        var result = await Run();
        void Expect(bool ok)
        {
            if (!ok) throw new Exception($"{scenario} · {result.Status} · {result.Step} · {result.Error}");
        }
        if (scenario is "no-backup" or "stale" or "quorum")
        {
            Expect(result.Status == "Maintenance paused" && result.Plan.Maintenance?.Phase == MaintenancePhase.Review &&
                fixture.Resets.Count == 0 && fixture.Drains.Count == 0 && fixture.Vms.Count == 3);
            return;
        }
        if (scenario is "membership" or "still-on")
        {
            Expect(result.Status == "Maintenance paused" && fixture.Resets.Count == 1 && fixture.Vms.Count == 3);
            return;
        }
        if (scenario is "timeout" or "reset-loss" or "destroy")
        {
            Expect(result.Status == "Maintenance paused" && !result.Error!.Contains("sensitive-value") && result.Nodes.Length == nodes.Length);
            fixture.Failure = "";
            result = await Run();
        }
        Expect(result.Status == "Complete" && result.Plan.ControlCount == (expand ? 3 : 1) && fixture.Vms.Count == result.Plan.ControlCount &&
            result.Nodes.Length == result.Plan.ControlCount && fixture.Bootstraps == 0 && fixture.Imports == 3 &&
            seed.Secrets == result.Secrets && vault.Open("talosconfig-1", result.Talosconfig!) == string.Join(',', result.Nodes.Select(n => n.Ip)));
        if (!expand) Expect(fixture.Resets.SequenceEqual(["demo-cp3", "demo-cp2"]) && fixture.RemovedNodes == 2);
    }
}

sealed partial class Fixture : IControlPlane, IControlIdentity
{
    public List<string> Resets { get; } = [];

    public Task<Guid> ControlUuid(Connection connection, Plan plan, Node node, bool poweredOn, CancellationToken ct)
    {
        if (Resets.Contains(node.Name) == poweredOn || !poweredOn && Failure == "still-on")
            throw new SafeError("Check VM power.");
        return Task.FromResult(new Guid(node.Name[^1], 0, 0, new byte[8]));
    }

    public Task<EtcdReport> Voters(string dir, Node[] controls, CancellationToken ct)
    {
        var voters = controls.Select(n => new EtcdMember(n.Name,
            Failure == "membership" && Resets.Count > 0 ? "new" : n.Id!, controls[0].Id!, 2, 1, 2, false, Failure == "quorum")).ToArray();
        return Task.FromResult(new EtcdReport(voters, voters.Length));
    }

    public Task CheckRemoval(string dir, Plan plan, MaintenanceNode victim, Guid uuid, CancellationToken ct) => Task.CompletedTask;

    public Task ResetControl(string dir, Node victim, CancellationToken ct)
    {
        if (Resets.Contains(victim.Name) || !Drains.Contains(victim.Name)) throw new Exception("Repeated or undrained reset");
        NodeGone = false;
        Resets.Add(victim.Name);
        if (Failure == "reset-loss") throw new TimeoutException("sensitive-value");
        return Task.CompletedTask;
    }

    public Task SetEndpoints(string dir, Node[] controls, CancellationToken ct) =>
        File.WriteAllTextAsync(Path.Combine(dir, "talosconfig"), string.Join(',', controls.Select(n => n.Ip)), ct);
}
