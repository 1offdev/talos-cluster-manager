namespace Manager;

internal static class ClusterComparison
{
    internal record Attribute(string Label, string Left, string Right);

    internal static IEnumerable<Attribute> Rows(Job left, ClusterObservation? first, Job right, ClusterObservation? second)
    {
        var a = Values(left, first);
        var b = Values(right, second);
        return a.Select(entry => new Attribute(entry.Key, entry.Value, b[entry.Key]));
    }

    private static Dictionary<string, string> Values(Job job, ClusterObservation? sample)
    {
        var plan = job.Plan;
        var nodes = job.Nodes.Where(n => !n.Removed && !n.Removing).ToArray();
        var measured = sample is { Stale: false } ? sample : null;
        var ready = measured?.Readiness is { Stale: false } live ? live : null;
        return new()
        {
            ["Environment"] = plan.Profile ?? "—",
            ["Labels"] = plan.Labels ?? "—",
            ["Recorded Talos"] = plan.Imported ? "Unknown" : plan.TalosVersion,
            ["Recorded Kubernetes"] = plan.Imported ? "Unknown" : plan.KubernetesVersion,
            ["Control planes / workers"] = $"{nodes.Count(n => n.Control)} / {nodes.Count(n => !n.Control)}",
            ["Worker groups"] = string.Join(", ", nodes.Where(n => !n.Control).GroupBy(n => n.Group ?? "Default")
                .OrderBy(g => g.Key).Select(g => $"{g.Key} ({g.Count()})")),
            ["vCPU"] = nodes.Sum(plan.Cpu).ToString(),
            ["RAM (GiB)"] = nodes.Sum(plan.Ram).ToString(),
            ["Disk (GiB)"] = nodes.Sum(plan.DiskSize).ToString(),
            ["API VIP"] = plan.Vip,
            ["Compute"] = plan.Placement.Compute,
            ["Networks"] = string.Join(", ", nodes.Select(n => plan.ForNode(n).Network).Distinct().Order()),
            ["Datastores"] = string.Join(", ", nodes.Select(n => plan.ForNode(n).Datastore).Distinct().Order()),
            ["Checked (UTC)"] = sample?.Checked.ToString("HH:mm:ss") ?? "—",
            ["API"] = ready?.Api ?? "Unknown",
            ["Nodes ready"] = ready?.Reported == null ? "Unknown" : $"{ready.Ready} / {nodes.Length}",
            ["etcd agreement"] = measured?.Etcd is not { } etcd ? "Unknown" : etcd.Converged ? "Yes" : "No",
            ["Pods ready"] = measured?.Pods is not { } pods ? "Unknown" : $"{pods.Count(p => p.Ready)} / {pods.Length}",
            ["Warning events"] = measured?.Events?.Count(e => e.Warning).ToString() ?? "Unknown",
            ["Talos client expiry"] = measured?.TalosExpiry?.ToString("yyyy-MM-dd") ?? "Unknown",
            ["Kubernetes client expiry"] = measured?.KubernetesExpiry?.ToString("yyyy-MM-dd") ?? "Unknown"
        };
    }
}
