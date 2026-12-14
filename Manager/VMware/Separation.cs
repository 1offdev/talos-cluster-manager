using System.Text.Json;

namespace Manager;

internal interface ISeparation
{
    Task<bool> HasRule(Connection connection, Plan plan, string name, Node[] members, CancellationToken ct);
    Task Separate(Connection connection, Plan plan, string name, Node[] members, CancellationToken ct);
}

public sealed partial class Vmware : ISeparation
{
    private static async Task CheckDrs(Govc vc, Placement placement)
    {
        if (!placement.Compute.StartsWith("ClusterComputeResource:") ||
            (await vc.Read(placement.Compute, "configurationEx.drsConfig.enabled")).Text("configurationEx.drsConfig.enabled") != "True")
            throw new SafeError("Host separation requires a vSphere cluster with DRS enabled.");
        await Require(vc, await Roles(vc), placement.Compute, "Host.Inventory.EditCluster");
    }

    public async Task<bool> HasRule(Connection connection, Plan plan, string name, Node[] members, CancellationToken ct)
    {
        var vc = new Govc(tools, connection, ct);
        var dc = Datacenter(plan.Placement, await vc.Instance());
        var cluster = plan.Placement.Compute;
        var rules = (await vc.Read(cluster, "configurationEx.rule")).Items("configurationEx.rule")
            .Where(r => r.GetProperty("name").GetString() == name).ToArray();
        if (rules.Length == 0) return false;
        var info = await vc.Run(["cluster.rule.info", "-json", "-dc", dc, "-cluster", cluster, "-name", name]);
        var rule = rules[0];
        if (rules.Length != 1 || !(JsonSerializer.Deserialize<string[]>(info) ?? []).Any(l => l.Trim() == "Type: ClusterAntiAffinityRuleSpec") ||
            !rule.TryGetProperty("enabled", out var enabled) || !enabled.GetBoolean() ||
            !rule.TryGetProperty("mandatory", out var mandatory) || !mandatory.GetBoolean() ||
            !rule.GetProperty("vm").EnumerateArray().Select(ManagedObject.Reference).Order().SequenceEqual(members.Select(n => n.Id).Order()))
            throw new SafeError($"Verify DRS rule {name}. Type, enforcement or VM membership differs.");
        return true;
    }

    public async Task Separate(Connection connection, Plan plan, string name, Node[] members, CancellationToken ct)
    {
        var vc = new Govc(tools, connection, ct);
        var dc = Datacenter(plan.Placement, await vc.Instance());
        await CheckDrs(vc, plan.Placement);
        foreach (var node in members)
            if (node.Id == null || await Find(connection, plan, node, ct) != node.Id)
                throw new SafeError("Verify unique VM names and ownership before applying a DRS rule.");
        if (await HasRule(connection, plan, name, members, ct)) throw new SafeError("The DRS rule already exists.");
        await vc.Run(["cluster.rule.create","-dc",dc,"-cluster",plan.Placement.Compute,"-name",name,
            "-anti-affinity","-enable","-mandatory", ..members.Select(n => n.Name)], 180);
    }
}

public sealed partial class Dispatcher
{
    private async Task SeparateHosts(Connection c, Job job, Plan plan, Node[] nodes, Func<string, Task> checkpoint, CancellationToken ct)
    {
        var groups = nodes.Where(n => n.Control ? plan.SeparateControls : plan.Group(n)?.SeparateHosts == true)
            .GroupBy(n => n.Group).ToArray();
        if (groups.Length == 0) return;
        if (vm is not ISeparation rules) throw new SafeError("DRS integration unavailable.");
        foreach (var group in groups)
        {
            var name = "separate-" + group.First().Name;
            var members = group.ToArray();
            var previous = job.Plan.RuleIntents ?? [];
            if (!await rules.HasRule(c, plan, name, members, ct))
            {
                if (previous.Contains(name))
                    throw new SafeError($"Check Recent Tasks. Restore mandatory VM anti-affinity rule {name} for the recorded group before retrying.");
                job.Plan = job.Plan with { RuleIntents = [.. previous, name] };
                await checkpoint("Creating mandatory DRS rule · " + name);
                await rules.Separate(c, plan, name, members, ct);
                if (!await rules.HasRule(c, plan, name, members, ct))
                    throw new SafeError($"Cannot verify DRS rule {name}. Check Recent Tasks.");
            }
            else if (!previous.Contains(name))
                throw new SafeError($"Unexpected DRS rule {name}. Verify the conflict in vCenter.");
            await checkpoint("Verified DRS separation · " + name);
        }
    }
}
