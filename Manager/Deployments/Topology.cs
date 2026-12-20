using System.Text.RegularExpressions;

namespace Manager;

internal static class Topology
{
    public static string PresetName(int controls, int workers, bool schedule) => (controls, workers, schedule) switch
    {
        (3, 2, false) => "Standard",
        (1, 0, true) => "Sandbox",
        (1, 1, false) => "Development",
        (3, 0, true) => "Compact",
        _ => "Custom"
    };

    public static string LayoutSummary(this Plan plan)
    {
        var controls = plan.ControlCount;
        var workers = plan.TotalWorkers;
        var counts = $"{controls} control plane{(controls == 1 ? "" : "s")} · {workers} worker{(workers == 1 ? "" : "s")}";
        if (plan.Imported) return counts;
        var layout = plan.Groups is { Length: > 0 } ? "Custom" : PresetName(controls, workers, plan.ScheduleControls);
        if (layout == "Sandbox") return "Sandbox · 1 combined node";
        if (layout == "Compact") return "Compact · 3 combined nodes";
        return $"{layout} · {counts}";
    }

    internal static string LayoutHelp(this Plan plan)
    {
        var purpose = plan.Imported
            ? "Import identifies VM roles. The original scheduling choice is unknown."
            : !plan.ScheduleControls
                ? "The plan reserves control planes for cluster services. Application pods normally run on workers."
                : plan.TotalWorkers == 0
                    ? "Each combined node runs control-plane services and can also host application pods. There are no separate worker VMs."
                    : "Application pods can share control planes with cluster services as well as run on workers.";
        return $"{plan.LayoutSummary()}. {purpose} Check Cluster health for current scheduling restrictions.";
    }

    public static Dictionary<string, string> Pairs(string? input, bool taints = false)
    {
        var values = new Dictionary<string, string>();
        if (string.IsNullOrWhiteSpace(input)) return values;
        foreach (var pair in input.Split(',', StringSplitOptions.TrimEntries))
        {
            var match = Regex.Match(pair, @"\A([a-zA-Z0-9](?:[a-zA-Z0-9_.-]{0,61}[a-zA-Z0-9])?)=([a-zA-Z0-9](?:[a-zA-Z0-9_.-]{0,61}[a-zA-Z0-9])?)(:NoSchedule|:PreferNoSchedule|:NoExecute)?\z");
            if (!match.Success || match.Groups[3].Success != taints || !values.TryAdd(match.Groups[1].Value, match.Groups[2].Value + match.Groups[3].Value))
                throw new SafeError(taints ? "Use unique taints such as workload=storage:NoSchedule." : "Use unique unprefixed labels such as workload=storage.");
        }
        return values;
    }

    public static Dictionary<string, string> EffectiveLabels(this WorkerGroup group)
    {
        var labels = Pairs(group.Labels);
        labels.TryAdd("workload", group.Name);
        return labels;
    }

    public static void Validate(Plan p)
    {
        var groups = p.Groups ?? [];
        if (p.ControlCount is not (1 or 3) || p.WorkerCount is < 0 or > 24 || groups.Length > 12 ||
            groups.Any(g => g.Count is < 1 or > 24) || p.ControlCount + p.TotalWorkers > 25)
            throw new SafeError("Choose one or three control planes, up to twelve groups and at most 25 VMs total.");
        if (!p.ScheduleControls && p.WorkerCount == 0 && groups.All(g => Pairs(g.Taints, true).Values
            .Any(t => t.EndsWith(":NoSchedule", StringComparison.Ordinal) || t.EndsWith(":NoExecute", StringComparison.Ordinal))))
            throw new SafeError("System pods need a place to run. Allow control-plane scheduling or add workers without NoSchedule or NoExecute taints.");
        if (p.SeparateControls && p.ControlCount < 2) throw new SafeError("Control-plane separation requires multiple control planes.");
        if (groups.Select(g => g.Name).Distinct().Count() != groups.Length)
            throw new SafeError("Choose a unique name for each worker group.");
        foreach (var g in groups)
        {
            if (!Regex.IsMatch(g.Name, @"\A[a-z](?:[a-z0-9-]{0,13}[a-z0-9])?\z") ||
                g.Cpu is < 2 or > 64 || g.Ram is < 4 or > 256 || g.Disk is < 50 or > 2048 || g.SeparateHosts && g.Count < 2)
                throw new SafeError("Check group sizing and names. Use 1–15 lowercase letters, digits or hyphens. Host separation requires at least two VMs.");
            Pairs(g.Labels);
            Pairs(g.Taints, true);
            if (g.Folder != null) Vmware.VerifyParent(p.Placement with { Folder = g.Folder });
        }
    }

    internal static Node[] Nodes(Plan p)
    {
        Validate(p);
        var prefix = p.Name + "-" + Guid.NewGuid().ToString("N")[..8] + "-";
        if (p.ControlCount != 3 || p.WorkerCount != 2 || p.Groups?.Length > 0)
            prefix += $"n{p.ControlCount + p.TotalWorkers}-";
        return [
            .. Enumerable.Range(1,p.ControlCount).Select(i => new Node(prefix + "cp" + i, true)),
            .. Enumerable.Range(1,p.WorkerCount).Select(i => new Node(prefix + "w" + i, false)),
            .. (p.Groups ?? []).SelectMany(g => Enumerable.Range(1,g.Count)
                .Select(i => new Node(prefix + g.Name + "-w" + i, false, Group:g.Name)))
        ];
    }

    public static Placement ForNode(this Plan p, Node n)
    {
        var g = p.Group(n);
        var target = p.Placement;
        return g == null ? target : target with
        {
            Pool = g.Pool ?? target.Pool,
            Datastore = g.Datastore ?? target.Datastore,
            Network = g.Network ?? target.Network,
            Folder = g.Folder ?? target.Folder
        };
    }
}
