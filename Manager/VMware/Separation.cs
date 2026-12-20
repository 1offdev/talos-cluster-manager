using System.Text.Json;

namespace Manager;

public record DrsRule(string Name, string Compute, int Key, Guid Uuid, string[] VmIds,
    bool Removing = false, bool Removed = false);

internal interface ISeparation
{
    Task<DrsRule?> InspectRule(Connection connection, Plan plan, string name, Node[] members, CancellationToken ct, DrsRule? expected = null);
    Task CheckRuleAccess(Connection connection, Plan plan, CancellationToken ct);
    Task RemoveRule(Connection connection, Plan plan, DrsRule rule, Node[] members, CancellationToken ct);
    Task Separate(Connection connection, Plan plan, string name, Node[] members, CancellationToken ct);
}

public sealed partial class Vmware : ISeparation
{
    private static async Task CheckDrs(Govc vc, Placement placement)
    {
        var compute = placement.Compute;
        if (compute.StartsWith("ComputeResource:", StringComparison.Ordinal))
            throw new SafeError($"Placement targets a standalone ESXi host ({compute}). Select a vSphere cluster under Placement → Compute resource or clear host separation.");
        if (!compute.StartsWith("ClusterComputeResource:", StringComparison.Ordinal))
            throw new SafeError("Cannot identify the compute resource. Refresh placement and select a vSphere cluster.");
        if (!(await vc.Read(compute, "configurationEx")).DrsEnabled())
            throw new SafeError($"vCenter reports DRS is off for {compute}. Check the selected cluster under Placement → Compute resource and verify Configure → vSphere DRS, or clear host separation.");
        await Require(vc, await Roles(vc), placement.Compute, "Host.Inventory.EditCluster");
    }

    public async Task<DrsRule?> InspectRule(Connection connection, Plan plan, string name, Node[] members,
        CancellationToken ct, DrsRule? expected = null)
    {
        var vc = new Govc(tools, connection, ct);
        var dc = Datacenter(plan.Placement, await vc.Instance());
        var cluster = plan.Placement.Compute;
        if (!cluster.StartsWith("ClusterComputeResource:") || expected != null && expected.Compute != cluster)
            throw new SafeError("Cannot verify the original DRS compute cluster.");
        var rules = (await vc.Read(cluster, "configurationEx.rule")).CheckedItems("configurationEx.rule")
            .Where(r => r.GetProperty("name").GetString() == name || expected != null &&
                r.TryGetProperty("ruleUuid", out var id) && Guid.TryParse(id.GetString(), out var uuid) && uuid == expected.Uuid)
            .ToArray();
        if (rules.Length == 0) return null;
        var rule = rules[0];
        if (rules.Length != 1 || rule.GetProperty("name").GetString() != name ||
            !rule.TryGetProperty("key", out var number) || !number.TryGetInt32(out var key) ||
            !rule.TryGetProperty("ruleUuid", out var value) || !Guid.TryParse(value.GetString(), out var uuid) || uuid == Guid.Empty ||
            expected != null && (expected.Name != name || expected.Uuid != uuid || expected.Key != key))
            throw new SafeError($"DRS rule {name} changed or its identity is ambiguous. Review VM/Host Rules in vCenter.");
        var info = await vc.Run(["cluster.rule.info", "-json", "-dc", dc, "-cluster", cluster, "-name", name]);
        if ((JsonSerializer.Deserialize<string[]>(info) ?? []).Count(l => l.Trim() == "Type: ClusterAntiAffinityRuleSpec") != 1 ||
            !rule.TryGetProperty("enabled", out var enabled) || !enabled.GetBoolean() ||
            !rule.TryGetProperty("mandatory", out var mandatory) || !mandatory.GetBoolean() ||
            !rule.TryGetProperty("vm", out var vms) || vms.ValueKind != JsonValueKind.Array)
            throw new SafeError($"Verify DRS rule {name}. Type, enforcement or VM membership differs.");
        var ids = vms.EnumerateArray().Select(ManagedObject.Reference).Order().ToArray();
        if (ids.Length < 2 || !ids.SequenceEqual(members.Select(n => n.Id).Order()) ||
            expected != null && !ids.SequenceEqual(expected.VmIds.Order()))
            throw new SafeError($"Verify DRS rule {name}. VM membership differs.");
        return new(name, cluster, key, uuid, ids);
    }

    public async Task CheckRuleAccess(Connection connection, Plan plan, CancellationToken ct)
    {
        var vc = new Govc(tools, connection, ct);
        Datacenter(plan.Placement, await vc.Instance());
        await Require(vc, await Roles(vc), plan.Placement.Compute, "Host.Inventory.EditCluster");
    }

    public async Task RemoveRule(Connection connection, Plan plan, DrsRule rule, Node[] members, CancellationToken ct)
    {
        var vc = new Govc(tools, connection, ct);
        var dc = Datacenter(plan.Placement, await vc.Instance());
        await Require(vc, await Roles(vc), plan.Placement.Compute, "Host.Inventory.EditCluster");
        // govc resolves the rule by name. Recheck its identity immediately before the request.
        if (await InspectRule(connection, plan, rule.Name, members, ct, rule) == null) return;
        await vc.Run(["cluster.rule.remove", "-dc", dc, "-cluster", rule.Compute, "-name", rule.Name], 180);
    }

    public async Task Separate(Connection connection, Plan plan, string name, Node[] members, CancellationToken ct)
    {
        var vc = new Govc(tools, connection, ct);
        var dc = Datacenter(plan.Placement, await vc.Instance());
        await CheckDrs(vc, plan.Placement);
        foreach (var node in members)
            if (node.Id == null || await Find(connection, plan, node, ct) != node.Id)
                throw new SafeError("Verify unique VM names and ownership before applying a DRS rule.");
        if (await InspectRule(connection, plan, name, members, ct) != null) throw new SafeError("The DRS rule already exists.");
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
            var owned = job.Plan.OwnedRules ?? [];
            if (await rules.InspectRule(c, plan, name, members, ct, owned.SingleOrDefault(r => r.Name == name)) == null)
            {
                if (previous.Contains(name))
                    throw new SafeError($"Check Recent Tasks. Restore mandatory VM anti-affinity rule {name} for the recorded group before retrying.");
                job.Plan = job.Plan with { RuleIntents = [.. previous, name] };
                await checkpoint("Creating mandatory DRS rule · " + name);
                await rules.Separate(c, plan, name, members, ct);
                // A matching rule found after an interrupted create may have been
                // restored by an operator. Only claim a confirmed creation.
                var created = await rules.InspectRule(c, plan, name, members, ct)
                    ?? throw new SafeError($"Cannot verify DRS rule {name}. Check Recent Tasks.");
                job.Plan = job.Plan with { OwnedRules = [.. owned, created] };
            }
            else if (!previous.Contains(name))
                throw new SafeError($"Unexpected DRS rule {name}. Verify the conflict in vCenter.");
            await checkpoint("Verified DRS separation · " + name);
        }
    }
}
