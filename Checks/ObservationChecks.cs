using Manager;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;

static class ObservationChecks
{
    public static async Task Run(string root)
    {
        var control = new Node("control", true, "vm-1", "192.0.2.1");
        foreach (var (spec, expected) in new[]
        {
            ("{}", "1 of 1"), ("""{"unschedulable":true}""", "0 of 1"),
            ("""{"taints":[{"effect":"NoSchedule"}]}""", "0 of 1"),
            ("""{"taints":[{"effect":"NoExecute"}]}""", "0 of 1"),
            ("""{"taints":[{"effect":"PreferNoSchedule"}]}""", "1 of 1"),
            ("""{"taints":[{}]}""", "Unknown"), ("null", "Unknown")
        })
        {
            using var document = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                metadata = new { name = "control", labels = new Dictionary<string,string> { ["node-role.kubernetes.io/control-plane"] = "" } },
                spec = JsonSerializer.Deserialize<JsonElement>(spec),
                status = new { addresses = new[] { new { type = "InternalIP", address = control.Ip } } }
            }));
            var machine = ObservationMonitor.Machine(document.RootElement, [control]) ?? throw new Exception("Missing control plane");
            var observation = new ClusterObservation(DateTime.UtcNow, null, null, null, null, null, null, null, [machine], null, null);
            if (!observation.ControlScheduling([control]).StartsWith(expected) ||
                observation.ControlScheduling([control, control with { Name = "other" }]) != "Unknown" ||
                (observation with { Checked = DateTime.UtcNow.AddMinutes(-2) }).ControlScheduling([control]) != "Unknown")
                throw new Exception("Unexpected control-plane scheduling count");
        }

        var options = new DbContextOptionsBuilder<Store>().UseSqlite($"Data Source={root}/observations.db").Options;
        await using var db = new Store(options);
        await ObservationMonitor.Initialize(db);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var row = new PerformancePoint("vm-1", now, 30, 50, 120, 400);
        await ObservationMonitor.History(db, 1, [row, row with { At = now - 90000 }], default);
        await ObservationMonitor.History(db, 2, [row with { Cpu = 0 }], default);
        await using var reopened = new Store(options);
        await ObservationMonitor.Initialize(reopened);
        var saved = await ObservationMonitor.History(reopened, 1, [row with { Cpu = 0 }], default);
        if (saved.Single() != row) throw new Exception("Unexpected vCenter history after restart.");

        var json = $$"""
        {"sample":[{"entity":{"type":"VirtualMachine","value":"vm-123"},
         "sampleInfo":[{"timestamp":"{{DateTimeOffset.FromUnixTimeSeconds(now):O}}","interval":20}],
         "value":[{"name":"cpu.usage.average","unit":"percent","instance":"","value":[3000]},
                  {"name":"mem.usage.average","unit":"percent","instance":"","value":[5000]},
                  {"name":"disk.usage.average","unit":"kiloBytesPerSecond","instance":"","value":[120]},
                  {"name":"net.usage.average","unit":"kiloBytesPerSecond","instance":"","value":[400]}]}]}
        """;
        var ids = new Dictionary<string, string> { ["VirtualMachine:vm-123"] = "vm-1" };
        if (Vmware.ParseCounters(json, ids, DateTimeOffset.UtcNow).Single() != row ||
            Vmware.ParseCounters(json, [], DateTimeOffset.UtcNow).Length > 0 ||
            Vmware.ParseCounters(json.Replace("[3000]", "[-1]"), ids, DateTimeOffset.UtcNow).Single().Cpu != null)
            throw new Exception("Wrong VM, scale or missing counter accepted.");
        foreach (var image in new[] { "Talos (v1.14.7)", "Talos Linux v1.14.7", "Talos v1.14.7" })
        {
            using var document = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                metadata = new { name = "worker" },
                status = new
                {
                    addresses = new[] { new { type = "InternalIP", address = "192.0.2.2" } },
                    nodeInfo = new { osImage = image, kubeletVersion = "v1.37.0" }
                }
            }));
            var machine = ObservationMonitor.Machine(document.RootElement, [new Node("worker", false, "vm-1", "192.0.2.2")]);
            if (machine?.OperatingSystem != "Talos v1.14.7") throw new Exception("Missing Talos node version.");
        }
        await EndToEnd(root);
        await AlertChecks.Run(root);
        Console.WriteLine("PASS observation coalescing, history retention, counter scope, services, etcd, workloads, logs and privacy");
    }

    private static async Task EndToEnd(string root)
    {
        await using var provider = new ServiceCollection().AddDbContextFactory<Store>(
            o => o.UseSqlite($"Data Source={root}/monitoring.db")).BuildServiceProvider();
        var factory = provider.GetRequiredService<IDbContextFactory<Store>>();
        var vault = new Vault(new EphemeralDataProtectionProvider());
        var tools = new SyntheticSources();
        var scratch = new Scratch(root);
        var monitor = new ObservationMonitor(factory, tools, vault, scratch, new ClusterMonitor(factory, scratch, tools, vault));
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        await ObservationMonitor.Initialize(db);
        db.Add(new Admin { Hash = "unused" });
        var node = new Node("vm-cp1", true, "vm-123", "192.0.2.2");
        var job = new Job
        {
            Status = "Complete",
            Name = "demo",
            Plan = new Plan("demo", "192.0.2.1", new()),
            Vip = "192.0.2.1",
            Nodes = [node],
            Kubeconfig = vault.Seal("kubeconfig-1", "secret-output"),
            Talosconfig = vault.Seal("talosconfig-1", "secret-output")
        };
        db.Add(job);
        await db.SaveChangesAsync();
        var samples = await Task.WhenAll(monitor.Read(job.Id, default), monitor.Read(job.Id, default));
        var sample = samples[0];
        if (!ReferenceEquals(sample, samples[1]) || sample.Hosts != null || sample.Readiness?.Ready != 1 ||
            sample.Etcd?.Converged != true || sample.Etcd.Leader != node.Name ||
            sample.Services?.Single().Health != "OK" || sample.TalosExpiry?.Year != 2032 ||
            sample.KubernetesExpiry != null || sample.Pods?.Single().State != "CrashLoopBackOff" ||
            sample.Events?.Single().Count != 8 || sample.Machines?.Single().Zone != "zone-a" ||
            JsonSerializer.Serialize(sample).Contains("secret-output"))
            throw new Exception("Monitoring projection or source isolation failed.");
        var lines = await monitor.Log(job.Id, node.Name, "kubelet", default);
        if (lines.Length != 2 || lines[1].Category != "Connection refused" ||
            JsonSerializer.Serialize(lines).Contains("secret-output"))
            throw new Exception("Log privacy failed.");
        foreach (var service in new[] { "--follow", "/var/log", "unknown" })
        {
            try { await monitor.Log(job.Id, node.Name, service, default); throw new Exception("Unknown service accepted."); }
            catch (SafeError) { }
        }
        var split = ObservationMonitor.ParseEtcd(SyntheticSources.Status.Replace("   face   9", "   bad   9"), [node]);
        if (split.Converged) throw new Exception("Missing leader accepted.");
        job.Status = "Destroyed";
        await db.SaveChangesAsync();
        try { await monitor.Read(job.Id, default); throw new Exception("Stale observation served after teardown."); }
        catch (InvalidOperationException) { }
        if (Directory.GetDirectories(root, "talos-job-observe-*").Length != 0)
            throw new Exception("Monitoring scratch files retained.");
    }

    private sealed class SyntheticSources : ITools
    {
        public const string Status = """
            NODE   MEMBER   DB SIZE   IN USE   LEADER   RAFT INDEX   RAFT TERM   RAFT APPLIED INDEX   LEARNER   PROTOCOL   STORAGE   ERRORS
            192.0.2.2   face   15 MB   10 MB (66.67%)   face   9   4   9   false   3.6.0   3.6.0
            """;
        public Task<Result> Run(string tool, string[] args, CancellationToken ct, Dictionary<string, string>? env = null,
            string? cwd = null, int seconds = 120, string? input = null)
        {
            var data = tool switch
            {
                "talosctl" when args[0] == "etcd" => Status,
                "talosctl" when args[0] == "services" => "192.0.2.2   kubelet   Running   OK   4m ago   secret-output",
                "talosctl" when args.Contains("info") => """{"certNotAfter":"2032-03-01"}""",
                "talosctl" when args is ["logs", "kubelet", "--tail", "80", ..] =>
                    "2026-11-28T12:00:00Z error connection refused secret-output\nsecret-output",
                "kubectl" when args[^1] == "--raw=/readyz" => "ok",
                "kubectl" when args[^1].StartsWith("--raw=/api/v1/nodes") => """
                    {"metadata":{},"items":[{"metadata":{"name":"node-a","labels":{"node-role.kubernetes.io/control-plane":"","topology.kubernetes.io/zone":"zone-a"}},
                    "status":{"addresses":[{"type":"InternalIP","address":"192.0.2.2"}],"conditions":[{"type":"Ready","status":"True"}]}}]}
                    """,
                "kubectl" when args[^1].StartsWith("--raw=/api/v1/events") => """
                    {"metadata":{},"items":[{"metadata":{"namespace":"sample"},"reason":"BackOff","type":"Warning",
                    "series":{"count":8,"lastObservedTime":"2026-11-28T12:00:00Z"},"message":"secret-output"}]}
                    """,
                "kubectl" when args[^1].StartsWith("--raw=/api/v1/pods") => """
                    {"metadata":{},"items":[{"metadata":{"namespace":"sample","name":"test","annotations":{"config":"secret-output"}},
                    "spec":{"nodeName":"node-a","containers":[{"env":[{"value":"secret-output"}]}]},
                    "status":{"phase":"Running","containerStatuses":[{"restartCount":3,"state":{"waiting":{"reason":"CrashLoopBackOff"}}}]}}]}
                    """,
                _ => null
            };
            return Task.FromResult(data == null ? new Result(1, "", "secret-output") : new Result(0, data, ""));
        }
    }
}
