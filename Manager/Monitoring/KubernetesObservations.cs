using System.Text.Json;
using System.Text.RegularExpressions;

namespace Manager;

public record ObservedPod(string Namespace, string Name, string Node, string Owner, string State, bool Ready, long Restarts);
public record WorkloadEvent(DateTime? Time, string Namespace, string Resource, string Reason, bool Warning, long Count);
public record KubeMachine(string Machine, string Node, string Zone, string Region, string Version, string OperatingSystem,
    string Architecture, bool Cordoned, string[] Pressures, bool? HasHardTaint = null);

public sealed partial class ObservationMonitor
{
    private record KubeState(ObservedPod[]? Pods, WorkloadEvent[]? Events, KubeMachine[]? Machines);
    private static JsonElement Field(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var result) ? result : default;
    private static IEnumerable<JsonElement> Elements(JsonElement element, string name) =>
        Field(element, name) is { ValueKind: JsonValueKind.Array } items ? items.EnumerateArray() : [];
    private static string Identifier(JsonElement element, string name)
    {
        var value = Field(element, name);
        return value.ValueKind == JsonValueKind.String && Regex.IsMatch(value.GetString()!, @"\A[a-zA-Z0-9._+-]{1,253}\z")
            ? value.GetString()! : "—";
    }

    private async Task<KubeState> LoadKube(string dir, string vip, Node[] nodes, bool available, CancellationToken ct)
    {
        if (!available) return new(null, null, null);
        async Task<T[]> Page<T>(string resource, Func<JsonElement, T> parse)
        {
            List<T> results = [];
            string next = "";
            for (var page = 0; page < 4; page++)
            {
                var path = $"/api/v1/{resource}?limit=250" + (next == "" ? "" : "&continue=" + Uri.EscapeDataString(next));
                var json = await Output(dir, "kubectl", ["--kubeconfig", "kubeconfig", "--server", $"https://{vip}:6443",
                    "--cache-dir", Path.Combine(dir, "cache"), "--request-timeout=5s", "get", "--raw=" + path], ct);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                results.AddRange(root.GetProperty("items").EnumerateArray().Take(250).Select(parse));
                next = Field(root.GetProperty("metadata"), "continue").ToString();
                if (string.IsNullOrEmpty(next) || next.Length > 4096) break;
            }
            return results.ToArray();
        }
        var pods = TryRead(() => Page("pods", Pod), ct);
        var events = TryRead(() => Page("events", Event), ct);
        var machines = TryRead(async () =>
        {
            var listed = await Page("nodes", item => Machine(item, nodes));
            return listed.OfType<KubeMachine>().GroupBy(m => m.Machine)
                .Where(g => g.Count() == 1).Select(g => g.Single()).ToArray();
        }, ct);
        await Task.WhenAll(pods, events, machines);
        return new(pods.Result, events.Result?.OrderByDescending(e => e.Time).ToArray(), machines.Result);
    }

    internal static ObservedPod Pod(JsonElement item)
    {
        var meta = item.GetProperty("metadata");
        var status = Field(item, "status");
        var controller = Elements(meta, "ownerReferences").FirstOrDefault(o => Field(o, "controller").ValueKind == JsonValueKind.True);
        var owner = controller.ValueKind == JsonValueKind.Object
            ? $"{Identifier(controller, "kind")}/{Identifier(controller, "name")}" : "—";
        var ready = Elements(status, "conditions").Any(c => Identifier(c, "type") == "Ready" && Identifier(c, "status") == "True");
        var containers = Elements(status, "containerStatuses").Concat(Elements(status, "initContainerStatuses")).ToArray();
        var restarts = containers.Sum(c => Field(c, "restartCount").ValueKind == JsonValueKind.Number ? c.GetProperty("restartCount").GetInt64() : 0L);
        var reason = containers.Select(c => Identifier(Field(Field(c, "state"), "waiting"), "reason")).FirstOrDefault(r => r != "—");
        return new(Identifier(meta, "namespace"), Identifier(meta, "name"), Identifier(Field(item, "spec"), "nodeName"),
            owner, reason ?? Identifier(status, "phase"), ready, restarts);
    }

    internal static WorkloadEvent Event(JsonElement item)
    {
        var meta = item.GetProperty("metadata");
        var series = Field(item, "series");
        var obj = Field(item, "involvedObject");
        var count = Field(series, "count").ValueKind == JsonValueKind.Number ? Field(series, "count") : Field(item, "count");
        DateTime? at = null;
        foreach (var value in new[] { Field(series, "lastObservedTime"), Field(item, "lastTimestamp"),
            Field(item, "eventTime"), Field(meta, "creationTimestamp") })
            if (value.ValueKind == JsonValueKind.String && value.TryGetDateTimeOffset(out var stamp))
            {
                at = stamp.UtcDateTime;
                break;
            }
        return new(at, Identifier(meta, "namespace"), $"{Identifier(obj, "kind")}/{Identifier(obj, "name")}",
            Identifier(item, "reason"), Identifier(item, "type") == "Warning", count.ValueKind == JsonValueKind.Number ? count.GetInt64() : 1);
    }

    private static bool? HardTaint(JsonElement spec)
    {
        if (spec.ValueKind != JsonValueKind.Object ||
            Field(spec, "unschedulable").ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Undefined))
            return null;
        var taints = Field(spec, "taints");
        if (taints.ValueKind == JsonValueKind.Undefined) return false;
        if (taints.ValueKind != JsonValueKind.Array) return null;
        foreach (var taint in taints.EnumerateArray())
        {
            var effect = Field(taint, "effect").ToString();
            if (effect is "NoSchedule" or "NoExecute") return true;
            if (effect != "PreferNoSchedule") return null;
        }
        return false;
    }

    internal static KubeMachine? Machine(JsonElement item, Node[] nodes)
    {
        var meta = item.GetProperty("metadata");
        var labels = Field(meta, "labels");
        var status = item.GetProperty("status");
        var info = Field(status, "nodeInfo");
        var ips = Elements(status, "addresses").Where(a => Identifier(a, "type") == "InternalIP")
            .Select(a => Identifier(a, "address")).ToHashSet();
        var matches = nodes.Where(n => n.Ip != null && ips.Contains(n.Ip)).ToArray();
        if (matches.Length != 1 || matches[0].Control != (Field(labels, "node-role.kubernetes.io/control-plane").ValueKind != JsonValueKind.Undefined))
            return null;
        var spec = Field(item, "spec");
        var pressure = Elements(status, "conditions").Where(c => Identifier(c, "status") == "True")
            .Select(c => Identifier(c, "type")).Where(t => t is "DiskPressure" or "MemoryPressure" or "PIDPressure" or "NetworkUnavailable").ToArray();
        var os = Field(info, "osImage").ToString();
        // Talos nodes may report the version in parentheses, e.g. Talos (v1.14.7).
        var talos = Regex.Match(os, @"\ATalos(?: Linux)? (?:\((?<version>v?[0-9.]+)\)|(?<version>v?[0-9.]+))\z");
        return new(matches[0].Name, Identifier(meta, "name"), Identifier(labels, "topology.kubernetes.io/zone"),
            Identifier(labels, "topology.kubernetes.io/region"), Identifier(info, "kubeletVersion"),
            talos.Success ? "Talos " + talos.Groups["version"].Value : Identifier(info, "operatingSystem"),
            Identifier(info, "architecture"), Field(spec, "unschedulable").ValueKind == JsonValueKind.True, pressure, HardTaint(spec));
    }
}
