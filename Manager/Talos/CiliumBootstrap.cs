using System.Text.Json;

namespace Manager;

// New-cluster bootstrap only. Ordinary readiness and maintenance never install a CNI.
internal sealed class CiliumBootstrap(ITools tools, string dir, ArtifactStore? artifacts)
{
    internal const string Version = "1.20.6";
    internal static readonly Artifact Chart = new("bootstrap-cilium", "Cilium and Hubble", "Pod networking", Version,
        $"https://raw.githubusercontent.com/cilium/charts/master/cilium-{Version}.tgz",
        "f7039072dc5b78e038aa6327deb37f6e74f9a0a659b9a2113e9616aab750d46a", 16L << 20);

    // Talos owns the cgroup and BPF mounts and forbids loading kernel modules from pods.
    internal static string Values(Plan plan) => $$"""
        ipam:
          mode: kubernetes
        kubeProxyReplacement: false
        securityContext:
          capabilities:
            ciliumAgent: [CHOWN, KILL, NET_ADMIN, NET_RAW, IPC_LOCK, SYS_ADMIN, SYS_RESOURCE, DAC_OVERRIDE, FOWNER, SETGID, SETUID]
            cleanCiliumState: [NET_ADMIN, SYS_ADMIN, SYS_RESOURCE]
        bpf:
          autoMount:
            enabled: false
        cgroup:
          autoMount:
            enabled: false
          hostRoot: /sys/fs/cgroup
        hubble:
          enabled: true
          tls:
            enabled: true
          relay:
            enabled: true
            tls:
              server:
                enabled: true
                mtls: true
        operator:
          replicas: {{(plan.ControlCount == 1 ? 1 : 2)}}
        """;

    private readonly Dictionary<string, string> environment = new()
    {
        ["KUBECONFIG"] = Path.Combine(dir, "kubeconfig"), ["HOME"] = dir,
        ["HELM_CONFIG_HOME"] = dir, ["HELM_DATA_HOME"] = dir, ["HELM_CACHE_HOME"] = dir
    };

    private Task<Result> Run(string command, string[] args, CancellationToken ct, int seconds = 45, string? input = null) =>
        tools.Run(command, args, ct, environment, dir, seconds, input);

    internal async Task Prepare(Plan plan, CancellationToken ct)
    {
        var path = Path.Combine(dir, Chart.FileName);
        if (artifacts == null) await ArtifactDownloads.Official(Chart, path, ct);
        else await artifacts.Fetch(Chart.Id, ct, path);
        var result = await Run("helm", ["template", "cilium", path, "-n", "kube-system", "--kube-version", plan.KubernetesVersion,
            "--values", "-"], ct, input: Values(plan));
        if (result.Code != 0 || !result.Output.Contains("tls-relay-client-ca-files:") ||
            !result.Output.Contains("name: hubble-relay") || result.Output.Contains("SYS_MODULE") ||
            result.Output.Contains("name: mount-bpf") || result.Output.Contains("name: mount-cgroup"))
            throw new SafeError("Cilium chart validation failed. Check the approved Helm version and Talos prerequisites.");
    }

    // Full Talos health waits for Ready nodes, which require a working CNI.
    internal async Task WaitForApi(string first, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(6));
        try
        {
            while (true)
            {
                try
                {
                    var config = await Run("talosctl", ["kubeconfig", "kubeconfig", "--merge=false", "--force",
                        "--talosconfig", "talosconfig", "-e", first, "-n", first], deadline.Token, 20);
                    if (config.Code == 0)
                    {
                        var ready = await Run("kubectl", ["get", "--raw=/readyz", "--request-timeout=8s"], deadline.Token, 12);
                        if (ready.Code == 0 && ready.Output.Trim() == "ok") return;
                    }
                }
                catch (ToolTimeout) { }
                await Task.Delay(TimeSpan.FromSeconds(5), deadline.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new SafeError("Cilium needs a reachable Kubernetes API. Check the VIP, TCP 6443 and etcd quorum before retrying.");
        }
    }

    internal async Task Install(Plan plan, Func<Guid, Task> recordIntent, CancellationToken ct)
    {
        var intent = plan.CiliumInstall ?? Guid.NewGuid();
        var description = $"tcm-cilium-{intent:N}";
        const string inspect = "Check Helm history for cilium in kube-system and inspect the Cilium pods. Retry only verifies the recorded installation.";
        if (plan.CiliumInstall == null)
        {
            var existing = await Run("kubectl", ["get", "daemonset/kube-flannel", "daemonset/cilium", "configmap/cilium-config",
                "daemonset/kube-flannel-ds", "-n", "kube-system", "--ignore-not-found", "-o", "name"], ct);
            var releases = await Run("helm", ["list", "-n", "kube-system", "--filter", "^cilium$", "--short"], ct);
            if (existing.Code != 0 || releases.Code != 0 ||
                !string.IsNullOrWhiteSpace(existing.Output) || !string.IsNullOrWhiteSpace(releases.Output))
                throw new SafeError("Cannot confirm an empty CNI installation. Inspect existing networking and Helm releases before retrying.");
            await recordIntent(intent);
            ct.ThrowIfCancellationRequested();
            var install = await Run("helm", ["install", "cilium", Path.Combine(dir, Chart.FileName), "-n", "kube-system",
                "--description", description, "--timeout", "5m", "--values", "-"], ct, 330, Values(plan));
            if (install.Code != 0) throw new SafeError(inspect);
        }
        var history = await Run("helm", ["history", "cilium", "-n", "kube-system", "--max", "1", "-o", "json"], ct);
        if (history.Code != 0 || !Matches(history.Output, description)) throw new SafeError(inspect);
        var rollout = await Run("kubectl", ["rollout", "status", "daemonset/cilium", "daemonset/cilium-envoy",
            "deployment/cilium-operator", "deployment/hubble-relay", "-n", "kube-system", "--timeout=360s"], ct, 380);
        if (rollout.Code != 0)
            throw new SafeError("Cilium or Hubble is not ready. Inspect kube-system events, registry access and node firewall settings. " + inspect);
    }

    private static bool Matches(string history, string description)
    {
        try
        {
            using var document = JsonDocument.Parse(history);
            var root = document.RootElement;
            return root.GetArrayLength() == 1 && root[0].GetProperty("description").GetString() == description &&
                root[0].GetProperty("status").GetString() == "deployed" && root[0].GetProperty("chart").GetString() == $"cilium-{Version}";
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException) { return false; }
    }
}
