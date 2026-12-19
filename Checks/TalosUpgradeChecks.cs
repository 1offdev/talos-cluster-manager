using System.Text.Json;
using Manager;

public static class TalosUpgradeChecks
{
    private sealed class Commands(string dir) : ITools, IHttpClientFactory
    {
        public readonly Queue<Result> Responses = [];
        public readonly List<string[]> Calls = [];

        public HttpClient CreateClient(string name) => throw new Exception("Unexpected image download");

        public Task<Result> Run(string tool, string[] args, CancellationToken ct, Dictionary<string, string>? env = null,
            string? cwd = null, int seconds = 120, string? input = null)
        {
            ct.ThrowIfCancellationRequested();
            Check(cwd == dir && seconds is > 0 and <= 5400);
            if (args.Contains("delete"))
            {
                using var options = JsonDocument.Parse(input!);
                Check(options.RootElement.GetProperty("preconditions").GetProperty("uid").GetString() == "bb2995eb-271a-42e8-8207-b950a61481e8");
            }
            else Check(input == null);
            Check(!args.Any(a => a.StartsWith("--force") || a.StartsWith("--insecure")));
            Check(tool == "kubectl" ? args.Any(a => a is "get" or "drain" or "wait" or "uncordon" or "patch" or "delete") && args.Contains("--kubeconfig") &&
                args.Contains("https://192.0.2.100:6443") : tool == "talosctl" && args.Contains("--talosconfig"));
            Calls.Add(args);
            return Task.FromResult(Responses.Dequeue());
        }
    }

    public static async Task Run(string root)
    {
        var dir = Path.Combine(root, "talos-upgrade");
        var commands = new Commands(dir);
        ITalosUpgrade engine = new TalosEngine(commands, commands);
        var nodes = Enumerable.Range(1, 5).Select(i => new Node("node" + i, i <= 3, Ip: $"192.0.2.{i}")).ToArray();
        var plan = new Plan("test", "192.0.2.100", new());
        const string server = """{"version":{"tag":"v1.14.7","arch":"amd64"},"platform":{"name":"vmware"}}""";
        const string controls = "192.0.2.1,192.0.2.2,192.0.2.3";
        var ok = new Result(0, "", "");
        var failure = new Result(1, "sensitive-value", "sensitive-value");
        var ct = CancellationToken.None;

        commands.Responses.Enqueue(ok with { Output = server });
        Check(await engine.Version(dir, nodes[4], nodes, ct) == "v1.14.7");
        var version = commands.Calls.Single();
        Check(version[0] == "version" && version.Contains("--json") && Flag(version, "-e") == controls && Flag(version, "-n") == "192.0.2.5");
        foreach (var invalid in new[] { "sensitive-value", """{"client":{"version":{"tag":"v1.14.8"}}}""",
            server + "\n" + server, server.Replace("v1.14.7", "v1.14.8-rc.1") })
        {
            commands.Responses.Enqueue(ok with { Output = invalid });
            await Reject(() => engine.Version(dir, nodes[4], nodes, ct));
        }

        var listing = JsonSerializer.Serialize(new
        {
            items = nodes.Select(node => new
            {
                metadata = new { labels = node.Control ? new Dictionary<string, string> { ["node-role.kubernetes.io/control-plane"] = "" } : new() },
                spec = new { },
                status = new
                {
                    addresses = new[] { new { type = "InternalIP", address = node.Ip } },
                    conditions = new[] { new { type = "Ready", status = "True" } }
                }
            })
        });
        Result[] healthy = [ok, ok, ok with { Output = "ok\n" }, ok with { Output = listing }];
        commands.Calls.Clear();
        foreach (var response in healthy) commands.Responses.Enqueue(response);
        await engine.Healthy(dir, plan, nodes, ct);
        Check(commands.Calls.Count == 4 && commands.Calls[0][0] == "health" &&
            Flag(commands.Calls[0], "--control-plane-nodes") == controls &&
            Flag(commands.Calls[0], "--worker-nodes") == "192.0.2.4,192.0.2.5" &&
            commands.Calls[1].Take(2).SequenceEqual(["etcd", "status"]) && Flag(commands.Calls[1], "-n") == controls &&
            commands.Calls[2].Contains("--raw=/readyz") && commands.Calls[3].Contains("nodes"));

        for (var i = 0; i < healthy.Length; i++)
        {
            foreach (var earlier in healthy.Take(i)) commands.Responses.Enqueue(earlier);
            commands.Responses.Enqueue(i == 3 ? ok with { Output = listing.Replace("control-plane", "worker") } : failure);
            await Reject(() => engine.Healthy(dir, plan, nodes, ct));
            Check(commands.Responses.Count == 0);
        }

        var cordoned = System.Text.Json.Nodes.JsonNode.Parse(listing)!;
        cordoned["items"]![4]!["spec"]!["unschedulable"] = true;
        foreach (var response in healthy.Take(3)) commands.Responses.Enqueue(response);
        commands.Responses.Enqueue(ok with { Output = cordoned.ToJsonString() });
        await Reject(() => engine.Healthy(dir, plan, nodes, ct));

        commands.Calls.Clear();
        Task Upgrade(Node target, string version) => engine.Upgrade(dir, target, version, nodes, ct);
        await Reject(() => Upgrade(nodes[0], "latest"));
        await Reject(() => Upgrade(nodes[4] with { Ip = "192.0.2.4,192.0.2.5" }, TalosEngine.Version));
        await Reject(() => engine.Healthy(dir, plan, nodes[..4], ct));
        Check(commands.Calls.Count == 0);

        commands.Responses.Enqueue(ok);
        await Upgrade(nodes[4], TalosEngine.Version);
        var upgrade = commands.Calls.Single();
        Check(upgrade[0] == "upgrade" && Flag(upgrade, "-e") == controls && Flag(upgrade, "-n") == "192.0.2.5" &&
            Flag(upgrade, "--image") == $"factory.talos.dev/vmware-installer/{ImageFactory.Schematic}:{TalosEngine.Version}" &&
            upgrade.Contains("--drain=true") && upgrade.Contains("--wait=true") && upgrade.Contains("--timeout=30m") &&
            upgrade.Contains("--drain-timeout=5m"));
        commands.Responses.Enqueue(failure);
        await Reject(() => Upgrade(nodes[0], TalosEngine.Version));
        Check(commands.Calls.Count == 2 && Flag(commands.Calls.Last(), "-n") == "192.0.2.1");
        commands.Calls.Clear();
        ITalosRollback rollback = (ITalosRollback)engine;
        var boot = Guid.Parse("e6342eaa-f665-4386-a42d-c698b999e109");
        var uid = Guid.Parse("bb2995eb-271a-42e8-8207-b950a61481e8");
        foreach (var (result, retry) in new[] {
            (failure, true), (ok, true), (failure with { Error = "x509: sensitive-value" }, false),
            (ok with { Output = "sensitive-value" }, false), (ok with { Output = """{"spec":{"schematicId":"other"}}""" }, false) })
        {
            commands.Responses.Enqueue(result);
            try { await rollback.Boot(dir, nodes[4], nodes, ct); throw new Exception("Unverified schematic accepted"); }
            catch (SafeError e) { Check((e is TalosReadUnavailable) == retry && !e.Message.Contains("sensitive-value")); }
        }
        commands.Responses.Enqueue(ok with { Output = """{"spec":{"schematicId":"unknown"}}""" });
        await Reject(() => rollback.Boot(dir, nodes[4], nodes, ct));
        commands.Responses.Enqueue(ok with { Output = JsonSerializer.Serialize(new { spec = new { schematicId = ImageFactory.Schematic } }) });
        commands.Responses.Enqueue(ok with { Output = boot + "\n" });
        Check(await rollback.Boot(dir, nodes[4], nodes, ct) == boot);
        Check(commands.Calls.Last()[1] == "/proc/sys/kernel/random/boot_id");
        var services = string.Join('\n', controls.Split(',').Select(ip => ip + " etcd Running OK 1h"));
        commands.Responses.Enqueue(ok with { Output = services.Replace(" OK ", " Fail ") });
        await Reject(() => rollback.CheckDrain(dir, plan, nodes[4], nodes, boot, true, ct));
        var node = cordoned["items"]![4]!;
        node["spec"]!["unschedulable"] = false;
        node["metadata"]!["uid"] = uid;
        node["metadata"]!["name"] = "worker";
        node["status"]!["nodeInfo"] = new System.Text.Json.Nodes.JsonObject { ["bootID"] = boot };
        node["status"]!["conditions"]![0]!["status"] = "False";
        foreach (var recovery in new[] { false, true })
        {
            commands.Responses.Enqueue(ok with { Output = services });
            commands.Responses.Enqueue(ok);
            commands.Responses.Enqueue(ok with { Output = "ok" });
            commands.Responses.Enqueue(ok with { Output = cordoned.ToJsonString() });
            if (!recovery)
            {
                await Reject(() => rollback.CheckDrain(dir, plan, nodes[4], nodes, boot, false, ct));
                continue;
            }
            var identity = await rollback.CheckDrain(dir, plan, nodes[4], nodes, boot, true, ct);
            Check(identity.Name == "worker" && identity.Uid == uid.ToString());
            commands.Responses.Enqueue(ok);
            await rollback.Drain(dir, plan, identity, ct);
            Check(commands.Calls.Last().Contains("--ignore-daemonsets") && !commands.Calls.Last().Contains("--delete-emptydir-data"));
            commands.Responses.Enqueue(failure);
            await Reject(() => rollback.Rollback(dir, nodes[4], nodes, ct));
            Check(commands.Calls.Count(a => a[0] == "rollback") == 1 && Flag(commands.Calls.Last(), "-n") == "192.0.2.5");
            node["spec"]!["unschedulable"] = true;
            node["status"]!["conditions"]![0]!["status"] = "True";
            foreach (var valid in new[] { false, true })
            {
                commands.Responses.Enqueue(ok);
                commands.Responses.Enqueue(ok);
                commands.Responses.Enqueue(ok with { Output = node.ToJsonString() });
                if (!valid)
                {
                    await Reject(() => rollback.RestoreScheduling(dir, plan, nodes[4], identity with { Uid = "other" }, boot, ct));
                    Check(!commands.Calls.Any(a => a.Contains("uncordon")));
                    continue;
                }
                commands.Responses.Enqueue(ok);
                await rollback.RestoreScheduling(dir, plan, nodes[4], identity, boot, ct);
                Check(commands.Calls.Last().Contains("uncordon") && commands.Responses.Count == 0);
            }
        }
        var tracker = new KubernetesRollout(nodes, "1.37.1");
        const string trace = """
             > "192.0.2.1": pre-pulling private-image
            updating "kube-apiserver" to version "1.37.1"
             > "192.0.2.4": starting update
             > "192.0.2.2": starting update
             > "192.0.2.2": waiting for kube-apiserver pod update
             < "192.0.2.2": successfully updated
             < "192.0.2.2": successfully updated
            updating "kube-controller-manager" to version "1.37.1"
            updating "kube-scheduler" to version "1.37.1"
            updating kube-proxy to version "1.37.1"
             > "192.0.2.1": starting update
            updating kubelet to version "1.37.1"
             > "192.0.2.5": starting update
             > "192.0.2.5": waiting for kubelet restart
             < "192.0.2.5": successfully updated
            updating manifests
            private-manifest
             > "192.0.2.1": starting update
            """;
        var updates = trace.Split('\n').Select(tracker.Read).OfType<KubernetesProgress>().ToArray();
        Check(updates.Length == 14 && updates.All(u => !u.Summary.Contains("private") && u.Vm != "node4"));
        Check(updates[4] is { Component: "API server", Vm: "node2", Confirmed: 1, Total: 3 });
        Check(updates[^2] is { Component: "Kubelet", Vm: "node5", Confirmed: 1, Total: 5 });
        Check(updates[^1].Completed.SequenceEqual(KubernetesRollout.Steps.Take(6)));
        if (!OperatingSystem.IsWindows())
        {
            var lines = new List<string>();
            var streamed = await Tools.Execute("/bin/sh", "test", ["-c",
                "printf 'first\\r\\n%06000d\\nlast' 1; echo secret >&2; exit 2"], ct, seconds: 5,
                onLine: line => { lines.Add(line); return Task.CompletedTask; });
            Check(streamed == new Result(2, "", "") && lines.SequenceEqual(["first", "last"]));
        }

        var maintenance = (IMaintenance)engine;
        plan = plan with { KubernetesVersion = "1.37.0" };
        Task Patch(bool preview) => maintenance.UpgradeKubernetes(dir, plan, nodes, "1.37.1", preview, ct);
        const string discovered = """
            discovered controlplane nodes ["192.0.2.1" "192.0.2.3" "192.0.2.2"]
            discovered worker nodes ["192.0.2.5" "192.0.2.4"]
            """;
        commands.Responses.Enqueue(ok with { Output = discovered.Replace("192.0.2.4", "192.0.2.6") });
        await Reject(() => Patch(true));
        commands.Responses.Enqueue(ok with { Output = discovered });
        await Patch(true);
        Check(commands.Calls.Last().Contains("--pre-pull-images=false") && commands.Calls.Last().Contains("--dry-run"));
        commands.Responses.Enqueue(ok);
        await Patch(false);
        var apply = commands.Calls.Last();
        Check(apply[0] == "upgrade-k8s" && Flag(apply, "-n") == "192.0.2.1" && Flag(apply, "-e") == controls &&
            Flag(apply, "--from") == "1.37.0" && Flag(apply, "--to") == "1.37.1" &&
            !apply.Contains("--dry-run") && apply.Contains("--manifests-no-prune"));
        var worker = new KubernetesIdentity("worker", uid.ToString());
        commands.Responses.Enqueue(ok);
        await maintenance.Schedule(dir, plan, worker, false, ct);
        using var patch = JsonDocument.Parse(Flag(commands.Calls.Last(), "-p"));
        Check(patch.RootElement[0].GetProperty("op").GetString() == "test" &&
            patch.RootElement[0].GetProperty("value").GetString() == worker.Uid &&
            patch.RootElement[1].GetProperty("value").GetBoolean());
        commands.Responses.Enqueue(ok);
        await maintenance.DeleteNode(dir, plan, worker, ct);
        Check(Flag(commands.Calls.Last(), "--raw") == "/api/v1/nodes/worker");
        commands.Responses.Enqueue(ok);
        await maintenance.Reboot(dir, nodes[4], nodes, ct);
        Check(commands.Calls.Last()[0] == "reboot" && Flag(commands.Calls.Last(), "-n") == "192.0.2.5");
        Console.WriteLine("PASS Talos health, upgrade, rollback, drain, scheduling, Kubernetes patch, discovery and UID preconditions");
    }

    static string Flag(string[] args, string name) => args[Array.IndexOf(args, name) + 1];

    static async Task Reject(Func<Task> operation)
    {
        try { await operation(); }
        catch (SafeError e) when (!e.Message.Contains("sensitive-value")) { return; }
        throw new Exception("Unsafe Talos operation accepted.");
    }

    static void Check(bool valid)
    {
        if (!valid) throw new Exception("Talos upgrade command contract violated.");
    }
}
