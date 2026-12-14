using System.Text.Json;
using Manager;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

internal sealed class MachineTools : ITools
{
    internal const string Initial = """
        version: v1alpha1
        machine:
            type: controlplane
        cluster:
            secret: sensitive-value
        ---
        apiVersion: v1alpha1
        kind: KubeClusterConfig
        clusterName: machine-test
        endpoint: https://192.0.2.99:6443
        ---
        apiVersion: v1alpha1
        kind: KubeNodeConfig
        labels:
            workload: alpha
            ignore: sensitive-value
        """;
    public string Current = Initial;
    public int Writes, DryRuns;
    public bool LoseReply, FailValidation, ChangeDuringValidation;
    public Task<Result> Run(string tool, string[] args, CancellationToken ct,
        Dictionary<string, string>? env = null, string? cwd = null, int seconds = 120, string? input = null)
    {
        if (tool != "talosctl" || !args.Contains("192.0.2.1")) return Task.FromResult(new Result(1, "", ""));
        if (args is ["get", "machineconfig", "v1alpha1" or "persistent", ..])
            return Task.FromResult(new Result(0, "spec: |\n    " + Current.Replace("\n", "\n    "), ""));
        if (args is ["patch", "machineconfig", "--mode", "no-reboot", "--patch-file", "patch.json", ..])
        {
            if (args.Contains("--dry-run"))
            {
                DryRuns++;
                if (FailValidation) return Task.FromResult(new Result(1, "", "sensitive-value"));
                if (ChangeDuringValidation) Current = Current.Replace("workload: beta", "workload: unreviewed");
            }
            else
            {
                Writes++;
                var patch = File.ReadAllText(Path.Combine(cwd!, "patch.json"));
                using var json = JsonDocument.Parse(patch);
                Current = Initial.Replace("workload: alpha", "workload: " + json.RootElement.GetProperty("labels").GetProperty("workload").GetString());
                if (LoseReply) throw new TimeoutException("sensitive-value");
            }
            return Task.FromResult(new Result(0, "sensitive-value", ""));
        }
        throw new Exception("Unexpected command");
    }
}

internal static class MachineChecks
{
    static readonly Placement Placement = new("dc", "compute", "ResourcePool:pool", "store", "net", "folder");
    static readonly Plan Plan = new("machine-test", "192.0.2.99", Placement, ControlCount: 1, WorkerCount: 0,
        ScheduleControls: true, Labels: "team=test");
    static readonly Node Node = new("demo-cp1", true, "vm-1", "192.0.2.1", DiskIdentity: "test", Mac: "02:00:00:00:00:01");

    internal static async Task Seed(string path, bool browser = false)
    {
        var vault = Keys(path);
        await using var db = new Store(new DbContextOptionsBuilder<Store>().UseSqlite($"Data Source={path}/manager.db").Options);
        await db.Database.EnsureCreatedAsync();
        await MachineLedger.Initialize(db);
        var generated = JsonSerializer.Serialize(new Dictionary<string, string> { ["controlplane.yaml"] = MachineTools.Initial });
        db.Add(new Job
        {
            Id = 1,
            Name = Plan.Name,
            Vip = Plan.Vip,
            Plan = Plan,
            Nodes = [Node],
            Status = "Complete",
            BootstrapConfirmed = true,
            Talosconfig = vault.Seal("talosconfig-1", "test"),
            Kubeconfig = vault.Seal("kubeconfig-1", "test"),
            Generated = vault.Seal("job-1", generated)
        });
        if (browser)
        {
            var password = Guid.NewGuid().ToString("N");
            await File.WriteAllTextAsync(Path.Combine(path, "test-password"), password);
            var admin = new Admin
            {
                Hash = "",
                Credentials = vault.Seal("vcenter",
                JsonSerializer.Serialize(new Connection("https://example.invalid/", "demo", "sensitive-value")))
            };
            admin.Hash = new Microsoft.AspNetCore.Identity.PasswordHasher<Admin>().HashPassword(admin, password);
            db.Add(admin);
        }
        await db.SaveChangesAsync();
    }

    static Vault Keys(string path) => new(DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(path, "keys")),
        options => options.SetApplicationName("TalosManager")));

    public static async Task Run(string root)
    {
        var path = Directory.CreateDirectory(Path.Combine(root, "machine-check")).FullName;
        await Seed(path);
        var vault = Keys(path);
        var source = Plan with
        {
            VCenter = "https://example.invalid/",
            Placement = Placement with { Pool = "ResourcePool:child" },
            NewPool = new("new-pool", Placement.Pool, "ResourcePool:child"),
            Groups = [new("runner", 2, 4, 8, 50, "env=test", SeparateHosts: true)],
            GatewayVip = "192.0.2.77"
        };
        var yaml = ClusterTemplate.From(source).Export();
        var template = ClusterTemplate.Parse(yaml);
        var fixture = new Fixture();
        var c = new Connection("https://example.invalid", "user", "sensitive-value");
        template.Profile.Validate(await fixture.Discover(c, Placement, default));
        if (template.VCenter != source.VCenter || template.Profile.Layout!.Groups.Single() != source.Groups[0] || template.Profile.Placement != Placement ||
            yaml.Contains("192.0.2") || yaml.Contains(Plan.Name) || yaml.Contains("new-pool") || yaml.Contains("child"))
            throw new Exception("Template leaked cluster identity or lost settings");
        foreach (var invalid in new[] { yaml + "\npassword: secret", yaml + "\nlabels: duplicate", yaml + "\n---\n{}",
            yaml.Replace("talos-manager/v1", "invalid"), yaml + "\nfoo: &a [*a]", yaml + "\nfoo: !!str x" })
        {
            try { ClusterTemplate.Parse(invalid); throw new Exception("Unsafe template accepted"); }
            catch (SafeError) { }
        }
        await using var provider = new ServiceCollection().AddDbContextFactory<Store>(o =>
            o.UseSqlite($"Data Source={path}/manager.db")).BuildServiceProvider();
        var factory = provider.GetRequiredService<IDbContextFactory<Store>>();
        await using var db = factory.CreateDbContext();
        db.Add(new Admin { Hash = "test", Credentials = vault.Seal("vcenter", JsonSerializer.Serialize(c)) });
        await db.SaveChangesAsync();
        var dispatcher = new Dispatcher(new(path), factory, vault, fixture, fixture, NullLogger<Dispatcher>.Instance);
        var tools = new MachineTools();
        var config = new MachineConfig(tools, dispatcher, vault, new(path));
        var worker = new MachineWorker(factory, config, vault, NullLogger<MachineWorker>.Instance);
        Task<Job> Read() => db.Jobs.AsNoTracking().SingleAsync();
        var first = await config.Inspect(db, await Read(), Node.Id!, default);
        if (first.Drift || JsonSerializer.Serialize(first).Contains("sensitive-value")) throw new Exception("Projection or drift");
        async Task Queue(MachineEdit edit)
        {
            const string status = "Config queued";
            var payload = vault.Seal("edit-1", JsonSerializer.Serialize(edit));
            await db.Database.ExecuteSqlAsync($"INSERT INTO MachineEdits VALUES (1, {payload})");
            await db.Jobs.ExecuteUpdateAsync(set => set.SetProperty(j => j.Status, status));
        }
        await Queue(new MachineEdit(Node.Id!, first.Current.Digest, "workload", "beta"));
        await worker.Next(default);
        var result = await Read();
        var second = await config.Inspect(db, result, Node.Id!, default);
        if (result.Status != "Complete" || tools.Writes != 1 || tools.DryRuns != 1 || second.History.Length != 2 ||
            second.Drift || second.Current.Labels["workload"] != "beta") throw new Exception("Verification or history");
        var rollback = MachineEdit.Restore(second, first.History[0]);
        var changes = rollback.Review(second.Current, second.History);
        if (changes is not [{ Key: "workload", Before: "beta", After: "alpha" }])
            throw new Exception("Rollback preview lost prior value.");
        static void Reject(Action action)
        {
            try { action(); throw new Exception("Unsafe rollback accepted."); }
            catch (SafeError) { }
        }
        Reject(() => rollback.Review(first.Current, second.History));
        Reject(() => (rollback with { Key = "other" }).Review(second.Current, second.History));
        Reject(() => (rollback with { Rollback = new(DateTime.UtcNow, first.Current.Digest) }).Review(second.Current, second.History));
        Reject(() => MachineEdit.Patch([new("unrelated", "value", null)]));
        Reject(() => MachineEdit.Patch([new("zone", null, "bad,value")]));
        var altered = MachineSnapshot.Read(MachineTools.Initial.Replace("sensitive-value", "different"), Plan, Node);
        Reject(() => MachineEdit.Verify(second.Current, altered, changes));

        // Reject both failed validation and an intervening edit, before sending any mutation.
        foreach (var failValidation in new[] { true, false })
        {
            await Queue(rollback);
            var saved = tools.Current;
            tools.FailValidation = failValidation;
            tools.ChangeDuringValidation = !failValidation;
            await worker.Next(default);
            if ((await Read()).Status != "Config paused" || tools.Writes != 1)
                throw new Exception("Applied a rejected or stale rollback.");
            tools.FailValidation = tools.ChangeDuringValidation = false;
            tools.Current = saved;
            db.ChangeTracker.Clear();
            var state = await db.Jobs.SingleAsync();
            var live = await config.Inspect(db, state, Node.Id!, default);
            await MachineLedger.Finish(db, vault, state, live, "No change observed after interruption", false);
        }

        await Queue(rollback);
        await worker.Next(default);
        var third = await config.Inspect(db, await Read(), Node.Id!, default);
        if (third.History.Length != 3 || third.Drift || third.Current.Digest != first.Current.Digest || tools.Writes != 2 ||
            !await db.AuditEvents.AnyAsync(e => e.Action.Contains("Verified label rollback")))
            throw new Exception("Rollback verification, history or audit missing.");
        Reject(() => MachineEdit.Restore(third, first.History[0]).Review(third.Current, third.History));

        await Queue(MachineEdit.Restore(third, second.History[^1]));
        tools.LoseReply = true;
        await worker.Next(default);
        var paused = await Read();
        if (paused.Status != "Config paused" || paused.Journal.Contains("sensitive-value") || !(
            await config.Inspect(db, paused, "", default)).Drift) throw new Exception("Uncertain rollback");
        foreach (var status in new[] { "Configuring", "Config queued" })
        {
            await db.Jobs.ExecuteUpdateAsync(set => set.SetProperty(j => j.Status, status));
            await worker.Next(default);
            if ((await Read()).Status != "Config paused" || tools.Writes != 3) throw new Exception("Repeated uncertain mutation");
        }
        Console.WriteLine("PASS reviewed label rollback, dry-run denial, intervening changes, protected fields and restart");
        Console.WriteLine("PASS YAML template safety, clone scope, machine versions, drift, no-reboot patch, ambiguous reply and restart");
    }
}
