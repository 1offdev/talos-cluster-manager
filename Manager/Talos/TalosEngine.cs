using System.Text.Json;

namespace Manager;

public sealed partial class TalosEngine(ITools tools, IHttpClientFactory clients) : ITalos
{
    public const string Version = "v1.14.8";
    public const string Kubernetes = "1.37.1";

    internal ArtifactStore? Artifacts { get; init; }
    internal CiliumBootstrap Cilium(string dir) => new(tools, dir, Artifacts);
    public Task<string> Image(CancellationToken ct, string version = TalosEngine.Version) => Artifacts?.Fetch("ova-" + version, ct) ?? ImageFactory.Acquire(clients, ct, version: version);

    public async Task<string> Secrets(string dir, CancellationToken ct, string version = TalosEngine.Version)
    {
        await Require(dir, ["gen", "secrets", "--talos-version", Release.Get(version).Version],
            "Talos secret generation failed. Verify talosctl and workspace permissions.", ct);
        return await File.ReadAllTextAsync(Path.Combine(dir, "secrets.yaml"), ct);
    }

    public async Task Generate(string dir, Plan plan, string secrets, CancellationToken ct)
    {
        Release.Validate(plan);
        Topology.Validate(plan);
        await File.WriteAllTextAsync(Path.Combine(dir, "secrets.yaml"), secrets, ct);
        // VMware disables predictable NIC names. Only control planes advertise the VIP.
        const string flannel = """
            apiVersion: v1alpha1
            kind: EthernetConfig
            name: flannel.1
            features:
              tx-checksum-ip-generic: false
            """;
        // Talos 1.14 generates CNI manifests on control planes only. Retain kube-proxy.
        const string removeFlannel = """
            apiVersion: v1alpha1
            kind: KubeFlannelCNIConfig
            $patch: delete
            """;
        var vip = JsonSerializer.Serialize(new
        {
            apiVersion = "v1alpha1",
            kind = "Layer2VIPConfig",
            name = plan.Vip,
            link = "eth0"
        });
        await Require(dir, [
            "gen", "config", plan.Name, $"https://{plan.Vip}:6443",
            "--with-secrets", "secrets.yaml", "--talos-version", plan.TalosVersion,
            "--install-image", $"factory.talos.dev/vmware-installer/{ImageFactory.Schematic}:{plan.TalosVersion}",
            "--kubernetes-version", plan.KubernetesVersion, "--with-docs=false", "--with-examples=false",
            plan.CiliumVersion == null ? "--config-patch" : "--config-patch-control-plane",
            plan.CiliumVersion == null ? flannel : removeFlannel, "--config-patch-control-plane", vip,
            "--force"
        ], "Talos configuration generation failed. Check the pinned CLI version, VIP and cluster name.", ct);

        // Talos 1.14 moved scheduling to KubeNodeConfig. A merge patch with
        // a null map entry leaves the generated taint intact.
        if (plan.ScheduleControls)
        {
            var path = Path.Combine(dir, "controlplane.yaml");
            var yaml = (await File.ReadAllTextAsync(path, ct)).ReplaceLineEndings("\n");
            const string taint = "\ntaints:\n    node-role.kubernetes.io/control-plane: NoSchedule\n";
            var start = yaml.IndexOf("\nkind: KubeNodeConfig\n", StringComparison.Ordinal);
            var index = yaml.IndexOf(taint, StringComparison.Ordinal);
            if (start < 0 || index < start || yaml[start..index].Contains("\n---") ||
                index != yaml.LastIndexOf(taint, StringComparison.Ordinal))
                throw new SafeError("Unexpected control-plane taint layout. Verify the pinned Talos CLI.");
            await File.WriteAllTextAsync(path, yaml.Replace(taint, "\ntaints: {}\n"), ct);
        }

        var roles = new List<string> { "controlplane", "worker" };
        foreach (var group in plan.Groups ?? [])
        {
            var labels = group.EffectiveLabels();
            var patch = JsonSerializer.Serialize(new
            {
                apiVersion = "v1alpha1",
                kind = "KubeNodeConfig",
                labels,
                taints = Topology.Pairs(group.Taints, true)
            });
            var role = "group-" + group.Name;
            await Require(dir, ["machineconfig", "patch", "worker.yaml", "-p", patch, "-o", role + ".yaml"],
                "Talos could not configure worker labels and taints. Check group settings.", ct);
            roles.Add(role);
        }
        foreach (var role in roles)
            await Require(dir, ["validate", "--mode", "cloud", "--config", role + ".yaml"],
                $"Talos rejected the {role} configuration. Verify the VMware patches and VIP.", ct);
    }

    public async Task WaitForApi(string dir, string ip, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 24; attempt++)
        {
            using var probe = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probe.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                var result = await tools.Run("talosctl", ["version", .. Target(ip)], probe.Token, cwd: dir);
                if (result.Code == 0 && result.Output.Contains("Server:", StringComparison.Ordinal))
                    return;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested && probe.IsCancellationRequested)
            {
                // VMware can report a DHCP lease before Talos starts its API.
            }

            await Task.Delay(TimeSpan.FromSeconds(5), ct);
        }
        throw new SafeError("Cannot authenticate to the first Talos control plane. Check port 50000, DHCP and guestinfo configuration before retrying.");
    }

    public async Task<bool> Bootstrapped(string dir, string ip, CancellationToken ct)
    {
        var members = await tools.Run("talosctl", ["etcd", "members", .. Target(ip)], ct, cwd: dir, seconds: 30);
        return members.Code == 0 && members.Output.Split('\n').Skip(1).Any(row =>
            row.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Contains($"https://{ip}:2380"));
    }

    public Task Bootstrap(string dir, string ip, CancellationToken ct) =>
        Require(dir, ["bootstrap", .. Target(ip)],
            "Bootstrap outcome unknown. Inspect etcd members on the first control plane. Retry only checks existing membership.", ct);

    public async Task<string> DiscoverVip(string dir, Plan plan, string[] addresses, CancellationToken ct)
    {
        // The VIP holder can report two addresses. Only try vCenter-observed control-plane NICs.
        foreach (var address in addresses.Distinct().Take(6))
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                await Require(dir, ["kubeconfig", "kubeconfig", "--merge=false", "--force", .. Target(address)],
                    "Cannot read the control-plane kubeconfig.", ct, 15);
            }
            catch (SafeError) when (!ct.IsCancellationRequested) { continue; }
            return await RecoveredConfig.Restrict(tools, dir, plan, ct, discover: true);
        }
        throw new SafeError("Cannot read the API VIP from Talos. Check the original talosconfig, guest addresses and TCP 50000 access to the control planes.");
    }

    public async Task Ready(string dir, Plan plan, Node[] nodes, CancellationToken ct)
    {
        var controls = nodes.Where(n => n.Control).Select(n => n.Ip!).ToArray();
        var first = controls.First();
        await Require(dir, ["--talosconfig", "talosconfig", "config", "endpoint", .. controls],
            "Could not update the Talos control-plane endpoints.", ct);
        await CheckTalos(dir, nodes, ct);
        await Require(dir, ["kubeconfig", "kubeconfig", "--merge=false", "--force", .. Target(first)],
            "Could not retrieve kubeconfig. Check control-plane API connectivity.", ct);

        if (plan.Imported || plan.Maintenance?.Action == MaintenanceAction.RotateClients) await RecoveredConfig.Restrict(tools, dir, plan, ct);
        await CheckKubernetes(dir, plan, nodes, ct);
    }

    private async Task CheckTalos(string dir, Node[] nodes, CancellationToken ct)
    {
        var controls = nodes.Where(n => n.Control).Select(n => n.Ip!).ToArray();
        var workers = nodes.Where(n => !n.Control).Select(n => n.Ip!).ToArray();
        var first = controls.First();
        await Require(dir, [
            "health", .. Target(first), "--wait-timeout", "15m",
            "--control-plane-nodes", string.Join(',', controls),
            .. workers.Length > 0 ? new[] { "--worker-nodes", string.Join(',', workers) } : Array.Empty<string>()
        ], "Talos health checks failed. Inspect etcd quorum, node communication, DNS and registry access.", ct, 930);
        await Require(dir, ["etcd", "status", "--talosconfig", "talosconfig", "-e", first, "-n", string.Join(',', controls)],
            "Cannot read etcd status from all control planes. Check cluster health and quorum.", ct);
    }

    private async Task CheckKubernetes(string dir, Plan plan, Node[] nodes, CancellationToken ct, bool requireSchedulable = false)
    {
        // Check the reserved address explicitly, including connectivity from this manager.
        string[] args = ["--kubeconfig", "kubeconfig", "--server", $"https://{plan.Vip}:6443",
            "--cache-dir", Path.Combine(dir, "kubecache"), "--request-timeout=30s"];
        var api = await tools.Run("kubectl", [.. args, "get", "--raw=/readyz"], ct, cwd: dir, seconds: 45);
        if (api.Code != 0 || api.Output.Trim() != "ok")
            throw new SafeError("Kubernetes is not ready at the VIP. Check routing, ARP and TCP 6443.");

        var result = await tools.Run("kubectl", [.. args, "get", "nodes", "-o", "json"], ct, cwd: dir, seconds: 45);
        try
        {
            if (result.Code != 0 || !AllReady(result.Output, nodes))
                throw new SafeError("Expected all nodes Ready with matching DHCP addresses and roles. Check kubectl get nodes -o wide.");
            if (requireSchedulable) VerifySchedulable(result.Output);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            throw new SafeError("Cannot verify Kubernetes node readiness. Check the node list and API credentials.");
        }
    }

    internal static bool AllReady(string output, Node[] expected)
    {
        var sample = ClusterMonitor.Parse(output, expected);
        return sample.Reported == expected.Length && sample.Ready == expected.Length;
    }

    private static string[] Target(string ip) => ["--talosconfig", "talosconfig", "-e", ip, "-n", ip];

    private async Task Require(string dir, string[] args, string message, CancellationToken ct, int seconds = 120)
    {
        var result = await tools.Run("talosctl", args, ct, cwd: dir, seconds: seconds);
        if (result.Code != 0)
            throw new SafeError(message);
    }
}
