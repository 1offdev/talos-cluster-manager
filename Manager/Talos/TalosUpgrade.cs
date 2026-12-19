using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Manager;

internal sealed class TalosReadUnavailable(string message) : SafeError(message);

public interface ITalosUpgrade
{
    Task<string> Version(string dir, Node node, Node[] nodes, CancellationToken ct);
    Task Healthy(string dir, Plan plan, Node[] nodes, CancellationToken ct);
    Task Upgrade(string dir, Node node, string target, Node[] nodes, CancellationToken ct);
}

public sealed partial class TalosEngine : ITalosUpgrade
{
    private async Task<string> ReadTalosIdentity(string dir, Node node, string field, string[] args, CancellationToken ct)
    {
        Result result;
        try { result = await tools.Run("talosctl", args, ct, cwd: dir, seconds: 30); }
        catch (ToolTimeout) { throw new TalosReadUnavailable($"Timed out reading {field} on {node.Name}."); }

        if (result.Code == 0 && !string.IsNullOrWhiteSpace(result.Output)) return result.Output;
        if (new[] { "permission denied", "permissiondenied", "unauthenticated", "x509:", "bad certificate" }
            .Any(marker => result.Error.Contains(marker, StringComparison.OrdinalIgnoreCase)))
            throw new SafeError($"Talos authentication or certificate verification failed reading {field} on {node.Name}. Check Talos credentials and trust.");
        throw new TalosReadUnavailable($"Cannot read {field} on {node.Name}. Check Talos API access and node readiness.");
    }

    async Task<string> ITalosUpgrade.Version(string dir, Node node, Node[] nodes, CancellationToken ct)
    {
        // v1.14.8 cmd/talosctl/cmd/talos/version.go emits one machine.Version
        // protobuf JSON object per server and omits the client in --json mode.
        var output = await ReadTalosIdentity(dir, node, "the Talos server version",
            ["version", "--json", .. SingleNode(node, nodes)], ct);

        try
        {
            using var doc = JsonDocument.Parse(output, new JsonDocumentOptions { AllowDuplicateProperties = false });
            var tag = doc.RootElement.GetProperty("version").GetProperty("tag").GetString();
            if (tag != null && Regex.IsMatch(tag, @"\Av[0-9]{1,4}\.[0-9]{1,4}\.[0-9]{1,4}\z"))
                return tag;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
        {
            // Fail closed on multiple servers, unknown schema or malformed output.
        }
        throw new SafeError("Expected one stable Talos server version. Check the pinned talosctl and selected node.");
    }

    public async Task Healthy(string dir, Plan plan, Node[] nodes, CancellationToken ct)
    {
        ValidateTopology(nodes);
        if (nodes.Length != plan.ControlCount + plan.TotalWorkers || nodes.Count(n => n.Control) != plan.ControlCount)
            throw new SafeError("Node counts differ from the deployment plan.");
        VipPool.Validate(plan.Vip);
        if (nodes.Any(n => n.Ip == plan.Vip))
            throw new SafeError("A guest address matches the Kubernetes VIP. Verify DHCP before upgrading.");
        await CheckTalos(dir, nodes, ct);
        await CheckKubernetes(dir, plan, nodes, ct, requireSchedulable: true);
    }

    private static void VerifySchedulable(string output)
    {
        // A node can report Ready while still cordoned after a failed drain.
        using var document = JsonDocument.Parse(output, new JsonDocumentOptions { AllowDuplicateProperties = false });
        foreach (var item in document.RootElement.GetProperty("items").EnumerateArray())
        {
            if (item.GetProperty("spec").TryGetProperty("unschedulable", out var cordoned) && cordoned.GetBoolean())
                throw new SafeError("A Kubernetes node is still cordoned. Verify drain and reboot status before restoring scheduling and continuing.");
        }
    }

    internal static string Installer(string target) =>
        $"factory.talos.dev/vmware-installer/{ImageFactory.Schematic}:{Release.Get(target).Version}";

    public Task Upgrade(string dir, Node node, string target, Node[] nodes, CancellationToken ct)
    {
        var image = Installer(target);
        // v1.14 stages the image before draining. A failed command must be
        // reconciled by the dispatcher even if the running version is unchanged.
        return Require(dir, [
            "upgrade", .. SingleNode(node, nodes), "--image", image,
            "--drain=true", "--drain-timeout=5m", "--wait=true", "--timeout=30m", "--progress=plain"
        ], "Talos upgrade did not confirm completion. Inspect the staged image, drain events, cordon state and running version before continuing.", ct, 2700);
    }

    private static string[] SingleNode(Node node, Node[] nodes)
    {
        ValidateTopology(nodes);
        if (!nodes.Contains(node))
            throw new SafeError("Upgrade target does not match the current node inventory.");

        // Drain needs control-plane access to obtain a Kubernetes client, even
        // when the sole target is a worker. Ignore potentially stale endpoints.
        var controls = string.Join(',', nodes.Where(n => n.Control).Select(n => n.Ip));
        return ["--talosconfig", "talosconfig", "-e", controls, "-n", node.Ip!];
    }

    private static void ValidateTopology(Node[] nodes, bool transition = false)
    {
        if (nodes.Length is < 1 or > 25 || nodes.Count(n => n.Control) is not (1 or 3) && !(transition && nodes.Count(n => n.Control) == 2) ||
            nodes.Select(n => n.Ip).Distinct().Count() != nodes.Length || nodes.Select(n => n.Name).Distinct().Count() != nodes.Length ||
            nodes.Any(n => n.Removing || n.Removed || !IPAddress.TryParse(n.Ip, out var ip) ||
                ip.GetAddressBytes().Length != 4 || ip.ToString() != n.Ip ||
                ip.GetAddressBytes()[0] is 0 or 127 or >= 224 || n.Ip.StartsWith("169.254.")))
            throw new SafeError("Verify unique guest addresses and expected control-plane and worker roles before changing Talos.");
    }
}
