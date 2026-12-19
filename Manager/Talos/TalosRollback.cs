using System.Text.Json;
using System.Text.RegularExpressions;

namespace Manager;

public record KubernetesIdentity(string Name, string Uid);

public interface ITalosRollback
{
    Task<Guid> Boot(string dir, Node node, Node[] nodes, CancellationToken ct);
    Task<KubernetesIdentity> CheckDrain(string dir, Plan plan, Node node, Node[] nodes, Guid boot, bool recovery, CancellationToken ct);
    Task Drain(string dir, Plan plan, KubernetesIdentity identity, CancellationToken ct);
    Task Rollback(string dir, Node node, Node[] nodes, CancellationToken ct);
    Task RestoreScheduling(string dir, Plan plan, Node node, KubernetesIdentity identity, Guid boot, CancellationToken ct);
}

public sealed partial class TalosEngine : ITalosRollback
{
    public async Task<Guid> Boot(string dir, Node node, Node[] nodes, CancellationToken ct)
    {
        var target = SingleNode(node, nodes);
        var image = await ReadTalosIdentity(dir, node, "the Image Factory schematic",
            ["get", "imagefactoryschematics.runtime.talos.dev", "image-factory-schematic", "-o", "json", .. target],
            ct);
        if (ReadSchematic(image) != ImageFactory.Schematic)
            throw new SafeError($"Image Factory schematic mismatch on {node.Name}. Verify the VMware installer and required vmtoolsd-guest-agent extension.");
        var id = await ReadTalosIdentity(dir, node, "the kernel boot ID", ["read", "/proc/sys/kernel/random/boot_id", .. target], ct);
        if (!Guid.TryParseExact(id.Trim(), "D", out var boot) || boot == Guid.Empty)
            throw new SafeError($"Invalid kernel boot ID on {node.Name}. Check the node and pinned talosctl version.");
        return boot;
    }

    private static string ReadSchematic(string output)
    {
        try
        {
            using var doc = JsonDocument.Parse(output, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var id = doc.RootElement.GetProperty("spec").GetProperty("schematicId").GetString();
            if (!string.IsNullOrWhiteSpace(id)) return id;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException) { }
        throw new SafeError("Malformed Image Factory schematic response. Verify the installed extensions and pinned talosctl version.");
    }

    private async Task<string> KubernetesCommand(string dir, Plan plan, string[] args, int seconds, CancellationToken ct)
    {
        var result = await tools.Run("kubectl", ["--kubeconfig", "kubeconfig", "--server", $"https://{plan.Vip}:6443",
            "--cache-dir", Path.Combine(dir, "cache"), .. args], ct, cwd: dir, seconds: seconds);
        if (result.Code != 0)
            throw new SafeError($"Kubernetes {args[0]} failed. Check the VIP, node status, disruption budgets and storage before continuing.");
        return result.Output;
    }

    public async Task<KubernetesIdentity> CheckDrain(string dir, Plan plan, Node node, Node[] nodes, Guid boot, bool recovery, CancellationToken ct)
    {
        // After a failed upgrade only the affected node may be NotReady.
        // All etcd services and the VIP must still be healthy.
        var controls = nodes.Where(n => n.Control).Select(n => n.Ip!).ToArray();
        var endpoints = string.Join(',', controls);
        var etcd = await tools.Run("talosctl", ["service", "--talosconfig", "talosconfig", "-e", endpoints, "-n", endpoints],
            ct, cwd: dir, seconds: 45);
        var healthy = etcd.Output.Split('\n').Select(row => row.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            .Where(fields => fields is [_, "etcd", "Running", "OK", ..]).Select(fields => fields[0]).ToHashSet();
        if (etcd.Code != 0 || !healthy.SetEquals(controls))
            throw new SafeError("Rollback requires healthy etcd services on every control plane.");
        await Require(dir, ["etcd", "status", "--talosconfig", "talosconfig", "-e", endpoints, "-n", endpoints],
            "Check etcd quorum and control-plane connectivity before rollback.", ct, 45);
        if ((await KubernetesCommand(dir, plan, ["get", "--raw=/readyz"], 30, ct)).Trim() != "ok")
            throw new SafeError("Kubernetes API readiness must recover before rollback.");

        var json = await KubernetesCommand(dir, plan, ["get", "nodes", "-o", "json"], 45, ct);
        var sample = ClusterMonitor.Parse(json, nodes);
        if (sample.Reported != nodes.Length || nodes.Any(n => sample.Nodes[n.Name] != "Ready" &&
            !(recovery && n == node && sample.Nodes[n.Name] == "Not ready")))
            throw new SafeError("Verify the node list and roles. All other nodes must be Ready.");
        VerifySchedulable(json);
        using var doc = JsonDocument.Parse(json);
        var matches = doc.RootElement.GetProperty("items").EnumerateArray().Where(item => Matches(item, node, boot)).ToArray();
        if (matches.Length != 1) throw new SafeError("Cannot associate the Kubernetes node with the current Talos boot.");
        return Identity(matches[0]);
    }

    private static bool Matches(JsonElement item, Node node, Guid boot)
    {
        var status = item.GetProperty("status");
        return status.GetProperty("addresses").EnumerateArray().Any(a => a.GetProperty("type").GetString() == "InternalIP" &&
            a.GetProperty("address").GetString() == node.Ip) &&
            status.GetProperty("nodeInfo").GetProperty("bootID").GetGuid() == boot;
    }

    private static KubernetesIdentity Identity(JsonElement item)
    {
        var metadata = item.GetProperty("metadata");
        var name = metadata.GetProperty("name").GetString();
        var uid = metadata.GetProperty("uid").GetString();
        if (name == null || !Regex.IsMatch(name, @"\A[a-z0-9][a-z0-9.-]{0,252}\z") || !Guid.TryParse(uid, out _))
            throw new SafeError("Kubernetes node identity could not be verified.");
        return new(name, uid!);
    }

    public async Task Drain(string dir, Plan plan, KubernetesIdentity identity, CancellationToken ct)
    {
        await KubernetesCommand(dir, plan, ["drain", identity.Name, "--ignore-daemonsets", "--timeout=5m"], 330, ct);
    }

    public Task Rollback(string dir, Node node, Node[] nodes, CancellationToken ct) =>
        Require(dir, ["rollback", .. SingleNode(node, nodes)],
            "Talos did not confirm rollback. Check the previous boot entry and VM console. Do not repeat the request.", ct, 90);

    public async Task RestoreScheduling(string dir, Plan plan, Node node, KubernetesIdentity identity, Guid boot, CancellationToken ct)
    {
        // The API can briefly report the previous boot as Ready after the VM restarts.
        await KubernetesCommand(dir, plan, ["wait", "--for=jsonpath={.status.nodeInfo.bootID}=" + boot,
            "node/" + identity.Name, "--timeout=5m"], 330, ct);
        await KubernetesCommand(dir, plan, ["wait", "--for=condition=Ready", "node/" + identity.Name, "--timeout=10m"], 630, ct);
        var json = await KubernetesCommand(dir, plan, ["get", "node", identity.Name, "-o", "json"], 45, ct);
        using var doc = JsonDocument.Parse(json);
        var item = doc.RootElement;
        if (Identity(item) != identity || !Matches(item, node, boot))
            throw new SafeError("The rebooted Kubernetes node identity changed. Verify the node before restoring scheduling.");
        if (item.GetProperty("spec").TryGetProperty("unschedulable", out var value) && value.GetBoolean())
            await KubernetesCommand(dir, plan, ["uncordon", identity.Name], 60, ct);
    }
}
