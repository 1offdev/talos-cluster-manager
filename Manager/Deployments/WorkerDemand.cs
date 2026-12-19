using System.Globalization;
using System.Text.Json;

namespace Manager;

// A conservative subset of scheduling. Do not add capacity for arbitrary Pending
// pods (for example an image pull, a volume conflict or an unmatched affinity).
internal static class WorkerDemand
{
    private static JsonElement Field(JsonElement item, string key) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(key, out var value) ? value : default;

    private static IEnumerable<JsonElement> Items(JsonElement item, string key) =>
        Field(item, key) is { ValueKind: JsonValueKind.Array } list ? list.EnumerateArray() : [];

    internal static Guid? Match(JsonElement pod, WorkerGroup group, DateTimeOffset now)
    {
        var meta = Field(pod, "metadata");
        var spec = Field(pod, "spec");
        var status = Field(pod, "status");
        if (!Guid.TryParse(Field(meta, "uid").ToString(), out var uid) || uid == Guid.Empty ||
            Field(meta, "deletionTimestamp").ToString() != "" ||
            Items(meta, "ownerReferences").Any(o => Field(o, "kind").ToString() == "DaemonSet") ||
            Field(status, "phase").ToString() != "Pending" || Field(spec, "nodeName").ToString() != "" ||
            Field(spec, "schedulerName").ToString() is not ("" or "default-scheduler") ||
            !Items(status, "conditions").Any(condition => Pressure(condition, now))) return null;

        if (new[] { "affinity", "topologySpreadConstraints", "schedulingGates", "resourceClaims", "overhead", "resources" }
            .Any(key => Field(spec, key).ValueKind != JsonValueKind.Undefined) ||
            Items(spec, "volumes").Any(v => Field(v, "persistentVolumeClaim").ValueKind != JsonValueKind.Undefined))
            return null;

        var selector = Field(spec, "nodeSelector");
        if (group.Name == "")
        {
            if (selector.ValueKind == JsonValueKind.Object && selector.EnumerateObject().Any()) return null;
        }
        else
        {
            var labels = group.EffectiveLabels();
            if (Field(selector, "workload").ToString() != labels["workload"] ||
                selector.EnumerateObject().Any(p => !labels.TryGetValue(p.Name, out var value) || p.Value.ToString() != value))
                return null;
            foreach (var (key, taint) in Topology.Pairs(group.Taints, true))
            {
                var parts = taint.Split(':');
                if (parts[1] != "PreferNoSchedule" && !Items(spec, "tolerations").Any(t =>
                    Field(t, "key").ToString() == key &&
                    (Field(t, "effect").ToString() == "" || Field(t, "effect").ToString() == parts[1]) &&
                    Field(t, "tolerationSeconds").ValueKind == JsonValueKind.Undefined &&
                    (Field(t, "operator").ToString() == "Exists" || Field(t, "value").ToString() == parts[0])))
                    return null;
            }
        }

        decimal cpu = 0, memory = 0;
        foreach (var container in Items(spec, "containers").Concat(Items(spec, "initContainers")))
        {
            var requests = Field(Field(container, "resources"), "requests");
            if (Items(container, "ports").Any(p => Field(p, "hostPort").ToString() != "")) return null;
            if (requests.ValueKind != JsonValueKind.Object) continue;
            foreach (var request in requests.EnumerateObject())
            {
                var raw = request.Value.ToString();
                if (Quantity(raw, request.Name == "cpu") is not decimal amount) return null;
                if (request.Name == "cpu") cpu += amount;
                else if (request.Name == "memory") memory += amount;
                else return null;
            }
        }
        // Reserve headroom for the OS and cluster services. Count init containers
        // concurrently to err on the side of skipping a marginal fit.
        return cpu <= group.Cpu * 0.9m && memory <= group.Ram * 0.9m && (cpu > 0 || memory > 0) ? uid : null;
    }

    private static bool Pressure(JsonElement condition, DateTimeOffset now)
    {
        if (Field(condition, "type").ToString() != "PodScheduled" || Field(condition, "status").ToString() != "False" ||
            Field(condition, "reason").ToString() != "Unschedulable" ||
            Field(condition, "lastTransitionTime") is not { ValueKind: JsonValueKind.String } stamp ||
            !stamp.TryGetDateTimeOffset(out var since) || since > now.AddMinutes(-2)) return false;
        var reason = Field(condition, "message").ToString().Split(". preemption:", 2)[0];
        return reason.Contains("Insufficient cpu", StringComparison.Ordinal) ||
            reason.Contains("Insufficient memory", StringComparison.Ordinal);
    }

    private static decimal? Quantity(string raw, bool cpu)
    {
        var end = raw.TakeWhile(c => char.IsAsciiDigit(c) || c == '.').Count();
        if (!decimal.TryParse(raw.AsSpan(0, end), NumberStyles.AllowDecimalPoint,
            CultureInfo.InvariantCulture, out var value) || value > long.MaxValue) return null;
        return (cpu, raw[end..]) switch
        {
            (true, "") or (false, "Gi") => value,
            (true, "m") => value / 1000,
            (false, "Mi") => value / 1024,
            (false, "Ki") => value / 1048576,
            (false, "") => value / 1073741824,
            _ => null
        };
    }
}
