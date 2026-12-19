using System.Text.Json;
using Manager;

public static class TalosChecks
{
    private sealed class Offline : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => throw new InvalidOperationException("Unexpected network request");
    }

    public static async Task Run()
    {
        var engine = new TalosEngine(new Tools(), new Offline());
        var plan = new Plan("test-cluster", "192.0.2.100", new());
        var dir = Directory.CreateTempSubdirectory().FullName;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(1));
            var ct = timeout.Token;
            var secrets = await engine.Secrets(dir, ct);
            await engine.Generate(dir, plan, secrets, ct);
            string Read(string role) => File.ReadAllText(Path.Combine(dir, role + ".yaml"));
            var tools = new Tools();
            ConsoleService.Backup(File.ReadAllText(Path.Combine(dir, "talosconfig")), plan.Name);
            var endpoint = await tools.Run("talosctl", ["--talosconfig", "talosconfig", "config", "endpoint", "192.0.2.1"], ct, cwd: dir);
            if (endpoint.Code != 0) throw new Exception("Could not create backup");
            var backup = File.ReadAllText(Path.Combine(dir, "talosconfig"));
            var clean = ConsoleService.Backup(backup, plan.Name);
            if (clean.Contains("192.0.2.1")) throw new Exception("Old endpoints retained");
            File.WriteAllText(Path.Combine(dir, "talosconfig"), clean);
            var info = await tools.Run("talosctl", ["--talosconfig", "talosconfig", "config", "info"], ct, cwd: dir);
            if (info.Code != 0 || !info.Output.Contains(plan.Name)) throw new Exception("Backup no longer usable");
            foreach (var bad in new[] { backup.Replace(plan.Name, "foreign"), backup + "\nexec: other", "sensitive-value" })
            {
                try { ConsoleService.Backup(bad, plan.Name); throw new Exception("Unsafe backup accepted"); }
                catch (SafeError) { }
            }
            var control = Read("controlplane");
            var worker = Read("worker");
            foreach (var role in new[] { "worker", "controlplane" })
            {
                var n = new Node("demo", role == "controlplane");
                var original = MachineSnapshot.Read(Read(role), plan, n);
                var patch = MachineEdit.Patch([new("environment", null, "review")]);
                var command = await tools.Run("talosctl", ["machineconfig", "patch", role + ".yaml", "-p", patch, "-o", role + "-edited.yaml"], ct, cwd: dir);
                var changed = MachineSnapshot.Read(Read(role + "-edited"), plan, n);
                if (command.Code != 0 || original.Digest == changed.Digest || changed.Labels["environment"] != "review")
                    throw new Exception("Generated config patch or drift failed.");
                MachineEdit.Verify(original, changed, [new("environment", null, "review")]);

                async Task<MachineSnapshot> Apply(string from, string to, LabelChange[] changes)
                {
                    var patched = await tools.Run("talosctl", ["machineconfig", "patch", from + ".yaml",
                        "-p", MachineEdit.Patch(changes), "-o", to + ".yaml"], ct, cwd: dir);
                    var validation = await tools.Run("talosctl", ["validate", "--mode", "cloud", "--config", to + ".yaml"], ct, cwd: dir);
                    if (patched.Code != 0 || validation.Code != 0) throw new Exception("Talos rejected a label patch.");
                    var after = MachineSnapshot.Read(Read(to), plan, n);
                    MachineEdit.Verify(MachineSnapshot.Read(Read(from), plan, n), after, changes);
                    return after;
                }

                var newer = await Apply(role + "-edited", role + "-newer", [
                    new("environment", "review", "demo"), new("tier", null, "extra")]);
                var restored = await Apply(role + "-newer", role + "-restored", MachineEdit.Differences(newer, changed));
                var cleanRole = await Apply(role + "-restored", role + "-original", MachineEdit.Differences(restored, original));
                if (restored.Digest != changed.Digest || cleanRole.Digest != original.Digest)
                    throw new Exception("Label rollback changed other machine settings.");
            }

            foreach (var config in new[] { control, worker })
            {
                if (!config.Contains("name: flannel.1") || !config.Contains("tx-checksum-ip-generic: false") ||
                    !config.Contains($"endpoint: https://{plan.Vip}:6443"))
                    throw new Exception("Missing VMware Flannel patch or Kubernetes API endpoint.");
            }
            if (!control.Contains("kind: Layer2VIPConfig") || !control.Contains("name: " + plan.Vip) ||
                !control.Contains("link: eth0") || worker.Contains("kind: Layer2VIPConfig"))
                throw new Exception("Incorrect Talos VIP configuration.");

            await engine.Generate(dir, plan, secrets, ct);
            var renewed = ConsoleService.Backup(File.ReadAllText(Path.Combine(dir, "talosconfig")), plan.Name);
            string Entry(string text, string key) => text.Split('\n').Single(line => line.TrimStart().StartsWith(key + ":"));
            if (Entry(renewed, "ca") != Entry(clean, "ca") || Entry(renewed, "crt") == Entry(clean, "crt") ||
                Entry(renewed, "key") == Entry(clean, "key"))
                throw new Exception("Renewal must replace both the client certificate and private key while retaining the CA.");
            if (control != Read("controlplane") || worker != Read("worker"))
                throw new Exception("Machine configurations changed on retry with saved secrets.");
            foreach (var release in Release.Supported)
                foreach (var k in Release.Kubernetes)
                {
                    await engine.Generate(dir, plan with { TalosVersion = release.Version, KubernetesVersion = k, Labels = "env=dev" }, secrets, ct);
                    if (!Read("controlplane").Contains($"kube-apiserver:v{k}") ||
                        !Read("worker").Contains($"vmware-installer/{ImageFactory.Schematic}:{release.Version}"))
                        throw new Exception("Version selection ignored");
                }
            var custom = plan with
            {
                ControlCount = 1,
                ScheduleControls = true,
                WorkerCount = 0,
                Groups = [new("runner", 2, 8, 16, 100, "env=test", "workload=runner:NoSchedule")]
            };
            await engine.Generate(dir, custom, secrets, ct);
            var runner = Read("group-runner");
            if (!control.Contains("node-role.kubernetes.io/control-plane: NoSchedule") ||
                Read("controlplane").Contains("node-role.kubernetes.io/control-plane: NoSchedule") ||
                !runner.Contains("workload: runner") || !runner.Contains("env: test") ||
                !runner.Contains("runner:NoSchedule") || runner.Contains("Layer2VIPConfig") || !runner.Contains("name: flannel.1"))
                throw new Exception("Group machine config incomplete.");
            await CiliumChecks.Run(engine, plan, dir, secrets, ct);
            foreach (var invalid in new[] { plan with { Labels = "a=b,a=c" }, plan with { KubernetesVersion = "latest" }, plan with { TalosVersion = "latest" }, plan with { CiliumVersion = "latest" } })
            {
                try { Release.Validate(invalid); throw new Exception("Invalid release or labels accepted"); }
                catch (SafeError) { }
            }
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }

        var nodes = Enumerable.Range(1, 5).Select(i => new Node($"node{i}", i <= 3, Ip: $"192.0.2.{i}")).ToArray();
        var output = JsonSerializer.Serialize(new
        {
            items = nodes.Reverse().Select(n => new
            {
                metadata = new
                {
                    labels = n.Control ? new Dictionary<string, string> { ["node-role.kubernetes.io/control-plane"] = "" } : new()
                },
                status = new
                {
                    addresses = new[] { new { type = "InternalIP", address = n.Ip } },
                    conditions = new[] { new { type = "Ready", status = "True" } }
                }
            })
        });

        if (!TalosEngine.AllReady(output, nodes) ||
            TalosEngine.AllReady(output.Replace("True", "False"), nodes) ||
            TalosEngine.AllReady(output.Replace("192.0.2.5", "192.0.2.4"), nodes) ||
            TalosEngine.AllReady(output.Replace("control-plane", "worker"), nodes) ||
            TalosEngine.AllReady(output, nodes[..4]))
            throw new Exception("Kubernetes readiness did not match node identity, role, count and conditions.");
        Console.WriteLine("PASS Talos cloud validation, retry stability, VMware patches and Kubernetes readiness");
    }
}
