using System.Text.Json;
using System.Text.RegularExpressions;

namespace Manager;

public record OfflineWorker(string Name, Guid Uuid);

public interface IMaintenance
{
    Task<bool> NodeExists(string dir, Plan plan, KubernetesIdentity identity, CancellationToken ct);
    Task DeleteNode(string dir, Plan plan, KubernetesIdentity identity, CancellationToken ct);
    Task<MaintenanceReport> Inspect(string dir, Plan plan, Node[] nodes, CancellationToken ct, OfflineWorker? offline = null);
    Task VerifyComponents(string dir, Plan plan, Node[] nodes, MaintenanceReport report, string[] allowed, CancellationToken ct);
    Task UpgradeKubernetes(string dir, Plan plan, Node[] nodes, string target, bool dryRun, CancellationToken ct, Func<KubernetesProgress, Task>? progress = null);
    Task Schedule(string dir, Plan plan, KubernetesIdentity identity, bool enable, CancellationToken ct);
    Task<bool> Drained(string dir, Plan plan, KubernetesIdentity identity, CancellationToken ct);
    Task Reboot(string dir, Node node, Node[] nodes, CancellationToken ct);
}

public sealed partial class TalosEngine : IMaintenance
{
    public async Task<MaintenanceReport> Inspect(string dir, Plan plan, Node[] nodes, CancellationToken ct, OfflineWorker? offline = null)
    {
        ValidateTopology(nodes, transition: plan.Maintenance?.ControlPlane != null);
        VipPool.Validate(plan.Vip);
        if ((await KubernetesCommand(dir, plan, ["get", "--raw=/readyz"], 30, ct)).Trim() != "ok")
            throw new SafeError("Kubernetes API readiness failed at the VIP.");
        var version = await KubernetesCommand(dir, plan, ["get", "--raw=/version"], 30, ct);
        var inventory = await KubernetesCommand(dir, plan, ["get", "nodes", "-o", "json"], 45, ct);
        var report = ParseMaintenance(version, inventory, nodes, offline);
        var controls = string.Join(',', nodes.Where(n => n.Control).Select(n => n.Ip));
        await Require(dir, ["etcd", "status", "--talosconfig", "talosconfig", "-e", controls, "-n", controls],
            "Cannot verify etcd on all control planes. Check quorum and Talos connectivity.", ct, 60);
        return report;
    }

    private static string StableVersion(JsonElement version)
    {
        var tag = version.GetString();
        if (tag == null || !Regex.IsMatch(tag, @"\Av[0-9]{1,4}\.[0-9]{1,4}\.[0-9]{1,4}\z"))
            throw new SafeError("Expected a stable Kubernetes patch release.");
        return tag[1..];
    }

    internal static MaintenanceReport ParseMaintenance(string version, string inventory, Node[] nodes, OfflineWorker? offline = null)
    {
        var sample = ClusterMonitor.Parse(inventory, nodes);
        if (sample.Reported != nodes.Length || nodes.Any(n => offline?.Name == n.Name
            ? n.Control || sample.Nodes[n.Name] is not ("Not ready" or "Unknown")
            : sample.Nodes[n.Name] != "Ready"))
            throw new SafeError("Expected every recorded node to be Ready with its verified role and internal address.");
        using var server = JsonDocument.Parse(version);
        using var list = JsonDocument.Parse(inventory);
        var result = new List<MaintenanceNode>();
        foreach (var item in list.RootElement.GetProperty("items").EnumerateArray())
        {
            var info = item.GetProperty("status").GetProperty("nodeInfo");
            var boot = info.GetProperty("bootID").GetGuid();
            var vm = nodes.Single(n => Matches(item, n, boot));
            if (offline?.Name == vm.Name && (!Guid.TryParse(info.GetProperty("systemUUID").GetString(), out var uuid) ||
                uuid != offline.Uuid))
                throw new SafeError("The offline worker BIOS UUID differs from Kubernetes. Check VM ownership and fencing.");
            result.Add(new(vm.Name, Identity(item), boot, StableVersion(info.GetProperty("kubeletVersion")),
                item.GetProperty("spec").TryGetProperty("unschedulable", out var flag) && flag.GetBoolean()));
        }
        if (result.Select(n => n.Identity.Name).Distinct().Count() != nodes.Length ||
            result.Select(n => n.Identity.Uid).Distinct().Count() != nodes.Length || result.Any(n => n.Boot == Guid.Empty))
            throw new SafeError("Kubernetes node identities or boot IDs are ambiguous.");
        return new(StableVersion(server.RootElement.GetProperty("gitVersion")), result.ToArray());
    }

    public async Task VerifyComponents(string dir, Plan plan, Node[] nodes, MaintenanceReport report, string[] allowed, CancellationToken ct)
    {
        if (!allowed.Contains(report.Server) || report.Nodes.Any(n => !allowed.Contains(n.Kubelet) || n.Cordoned))
            throw new SafeError("Check the API and kubelet versions and ensure all nodes are schedulable.");
        // v1.14.8 Talos templates label each static pod and the proxy DaemonSet with k8s-app.
        string[] components = ["kube-apiserver", "kube-scheduler", "kube-controller-manager", "kube-proxy"];
        var json = await KubernetesCommand(dir, plan,
            ["get", "pods", "-n", "kube-system", "-l", $"k8s-app in ({string.Join(',', components)})", "-o", "json"], 45, ct);
        using var doc = JsonDocument.Parse(json);
        var expected = new HashSet<(string Node, string Component)>();
        foreach (var node in nodes)
        {
            var item = report.Nodes.Single(n => n.Vm == node.Name);
            foreach (var component in components.Where(c => node.Control || c == "kube-proxy"))
                expected.Add((item.Identity.Name, component));
        }
        foreach (var pod in doc.RootElement.GetProperty("items").EnumerateArray())
        {
            var meta = pod.GetProperty("metadata");
            var spec = pod.GetProperty("spec");
            var component = meta.GetProperty("labels").GetProperty("k8s-app").GetString()!;
            var name = spec.GetProperty("nodeName").GetString()!;
            var image = spec.GetProperty("containers").EnumerateArray().Single(x => x.GetProperty("name").GetString() == component)
                .GetProperty("image").GetString();
            if (meta.TryGetProperty("deletionTimestamp", out _) || !expected.Remove((name, component)) ||
                !allowed.Any(v => image == $"registry.k8s.io/{component}:v{v}") ||
                !pod.GetProperty("status").GetProperty("conditions").EnumerateArray().Any(c =>
                    c.GetProperty("type").GetString() == "Ready" && c.GetProperty("status").GetString() == "True"))
                throw new SafeError("Check Kubernetes system pod versions, node placement and readiness before continuing.");
        }
        if (expected.Count != 0)
            throw new SafeError("Expected the API server, scheduler and controller manager per control plane and kube-proxy per node.");
    }

    public async Task UpgradeKubernetes(string dir, Plan plan, Node[] nodes, string target, bool dryRun, CancellationToken ct, Func<KubernetesProgress, Task>? progress = null)
    {
        if (MaintenanceIntent.NextKubernetes(plan.KubernetesVersion) != target)
            throw new SafeError("Unsupported Kubernetes upgrade path.");
        // One control plane is the entry point. The pinned CLI sequences
        // component patches across the cluster, then upgrades kubelets serially.
        var entry = nodes.First(n => n.Control);
        string[] args = [
            "upgrade-k8s", .. SingleNode(entry, nodes), "--endpoint", $"https://{plan.Vip}:6443",
            "--from", plan.KubernetesVersion, "--to", target, "--upgrade-kubelet=true",
            "--manifests-no-prune", "--with-docs=false", "--with-examples=false",
            .. dryRun ? new[] { "--dry-run", "--pre-pull-images=false" } : new[] { "--pre-pull-images=true" }
        ];
        var rollout = new KubernetesRollout(nodes, target);
        var result = dryRun
            ? await tools.Run("talosctl", args, ct, cwd: dir, seconds: 300)
            : await tools.RunStreaming("talosctl", args, ct, dir, 5400, async line =>
            {
                if (progress != null && rollout.Read(line) is { } update) await progress(update);
            });
        if (result.Code != 0)
            throw new SafeError(dryRun ? "Kubernetes dry run failed. Check Talos compatibility, permissions and API health." :
                "Upgrade did not confirm completion. Inspect component versions, registry access and manifest synchronization.");
        if (dryRun)
        {
            VerifyDiscovery(result.Output, "controlplane", nodes.Where(n => n.Control));
            VerifyDiscovery(result.Output, "worker", nodes.Where(n => !n.Control));
        }
    }

    static void VerifyDiscovery(string output, string role, IEnumerable<Node> expected)
    {
        var prefix = $"discovered {role} nodes [";
        var lines = output.Split('\n').Where(s => s.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        if (lines.Length == 1 && lines[0].TrimEnd().EndsWith(']'))
        {
            var ips = lines[0].TrimEnd()[prefix.Length..^1].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (ips.Order().SequenceEqual(expected.Select(n => $"\"{n.Ip}\"").Order())) return;
        }
        throw new SafeError("Talos discovery differs from the verified VM inventory. Check node roles and network addresses.");
    }

    public async Task Schedule(string dir, Plan plan, KubernetesIdentity identity, bool enable, CancellationToken ct)
    {
        // Atomic UID precondition guards against a Kubernetes name being reused.
        var patch = JsonSerializer.Serialize(new object[] {
            new { op = "test", path = "/metadata/uid", value = identity.Uid },
            new { op = "add", path = "/spec/unschedulable", value = !enable }
        });
        await KubernetesCommand(dir, plan, ["patch", "node", identity.Name, "--type=json", "-p", patch], 45, ct);
    }

    public async Task<bool> Drained(string dir, Plan plan, KubernetesIdentity identity, CancellationToken ct)
    {
        var json = await KubernetesCommand(dir, plan, ["get", "pods", "--all-namespaces",
            "--field-selector", "spec.nodeName=" + identity.Name, "-o", "json"], 60, ct);
        using var doc = JsonDocument.Parse(json);
        foreach (var pod in doc.RootElement.GetProperty("items").EnumerateArray())
        {
            var meta = pod.GetProperty("metadata");
            if (pod.GetProperty("status").GetProperty("phase").GetString() is "Succeeded" or "Failed") continue;
            if (meta.TryGetProperty("annotations", out var annotations) && annotations.TryGetProperty("kubernetes.io/config.mirror", out _)) continue;
            if (meta.TryGetProperty("ownerReferences", out var owners) && owners.EnumerateArray().Any(o =>
                o.GetProperty("kind").GetString() == "DaemonSet" && o.TryGetProperty("controller", out var controller) && controller.GetBoolean())) continue;
            return false;
        }
        return true;
    }

    public async Task<bool> NodeExists(string dir, Plan plan, KubernetesIdentity identity, CancellationToken ct)
    {
        var json = await KubernetesCommand(dir, plan, ["get", "node", identity.Name, "--ignore-not-found", "-o", "json"], 45, ct);
        if (string.IsNullOrWhiteSpace(json)) return false;
        using var doc = JsonDocument.Parse(json);
        if (Identity(doc.RootElement) != identity)
            throw new SafeError("The old node name now belongs to a different UID. Review Kubernetes inventory.");
        return true;
    }

    public async Task DeleteNode(string dir, Plan plan, KubernetesIdentity identity, CancellationToken ct)
    {
        // kubectl delete by name alone can delete a newer registration. The
        // API server checks the saved UID atomically on a raw DELETE request.
        var body = JsonSerializer.Serialize(new { apiVersion = "v1", kind = "DeleteOptions", preconditions = new { uid = identity.Uid } });
        var result = await tools.Run("kubectl", ["--kubeconfig", "kubeconfig", "--server", $"https://{plan.Vip}:6443",
            "--cache-dir", Path.Combine(dir, "cache"), "delete", "--raw", "/api/v1/nodes/" + identity.Name, "-f", "-"],
            ct, cwd: dir, seconds: 60, input: body);
        if (result.Code != 0)
            throw new SafeError("Kubernetes did not confirm node removal. Verify the old UID and deletion state.");
    }

    public Task Reboot(string dir, Node node, Node[] nodes, CancellationToken ct) =>
        Require(dir, ["reboot", .. SingleNode(node, nodes), "--wait=true", "--timeout=15m", "--progress=plain"],
            "Reboot outcome is uncertain. Inspect the VM console and the kernel boot ID before resuming.", ct, 960);
}
