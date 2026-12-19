namespace Manager;

public sealed record KubernetesProgress(string Component, string Detail, string? Vm, int Confirmed, int Total, string[] Completed)
{
    internal string Summary => string.Join(" · ", new[] { Component, Vm, Detail,
        Total > 0 ? $"{Confirmed}/{Total} confirmed" : null }.Where(value => value != null));
}

// talosctl v1.14.8 pkg/cluster/kubernetes/{talos_managed,kubelet}.go.
// Never persist CLI lines, image references or manifest diffs. The worker verifies cluster state independently.
internal sealed class KubernetesRollout(Node[] nodes, string target)
{
    internal static readonly string[] Steps =
        ["Image preparation", "API server", "Controller manager", "Scheduler", "kube-proxy configuration", "Kubelet", "Manifests"];

    private readonly string[] headers =
    [
        "",
        $"updating \"kube-apiserver\" to version \"{target}\"",
        $"updating \"kube-controller-manager\" to version \"{target}\"",
        $"updating \"kube-scheduler\" to version \"{target}\"",
        $"updating kube-proxy to version \"{target}\"",
        $"updating kubelet to version \"{target}\"",
        "updating manifests"
    ];
    private readonly HashSet<string> confirmed = [];
    private readonly List<string> completed = [];
    private int stage;
    private string? current;
    private KubernetesProgress? last;

    internal KubernetesProgress? Read(string line)
    {
        if (line.Length is 0 or > 512 || stage == 6) return null;
        var next = Array.IndexOf(headers, line);
        if (next > stage)
        {
            // The CLI runs these stages serially. Only credit stages we actually observed.
            if (last != null) completed.Add(Steps[stage]);
            stage = next;
            confirmed.Clear();
            current = null;
            return Update(stage == 6 ? "Synchronizing" : "Starting");
        }
        if (!line.StartsWith(" > \"", StringComparison.Ordinal) && !line.StartsWith(" < \"", StringComparison.Ordinal)) return null;
        var split = line.IndexOf("\": ", 4, StringComparison.Ordinal);
        if (split < 0) return null;
        var ip = line[4..split];
        var node = nodes.FirstOrDefault(n => n.Ip == ip);
        if (node == null || stage is >= 1 and <= 4 && !node.Control) return null;
        var message = line[(split + 3)..];
        if (line[1] == '<')
        {
            if (stage is 0 or 4 || message != "successfully updated" || current != node.Name || !confirmed.Add(node.Name))
                return null;
            return Update("Updated", node.Name);
        }
        if (stage == 0)
            return message.StartsWith("pre-pulling ", StringComparison.Ordinal) ? Update("Pulling images", node.Name) : null;
        if (message == "starting update" && !confirmed.Contains(node.Name))
        {
            current = node.Name;
            return Update("Updating", current);
        }
        if (current != node.Name || confirmed.Contains(node.Name)) return null;
        return message switch
        {
            "waiting for kubelet restart" => Update("Waiting for restart", current),
            "waiting for node update" => Update("Waiting for node update", current),
            "waiting for kube-apiserver pod update" or "waiting for kube-controller-manager pod update" or
            "waiting for kube-scheduler pod update" => Update("Waiting for pod readiness", current),
            _ => null
        };
    }

    private KubernetesProgress? Update(string detail, string? vm = null)
    {
        if (last?.Component == Steps[stage] && last.Detail == detail && last.Vm == vm) return null;
        var total = stage switch { 1 or 2 or 3 => nodes.Count(n => n.Control), 5 => nodes.Length, _ => 0 };
        return last = new(Steps[stage], detail, vm, confirmed.Count, total, [.. completed]);
    }
}
