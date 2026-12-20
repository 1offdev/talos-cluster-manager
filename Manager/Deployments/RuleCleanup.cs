namespace Manager;

public sealed partial class Dispatcher
{
    private async Task RemoveSeparationRules(Store db, Job job, Connection connection, Plan plan,
        Node[] nodes, CancellationToken ct)
    {
        var owned = plan.OwnedRules ?? [];
        var intents = plan.RuleIntents ?? [];
        foreach (var name in intents.Except(owned.Select(r => r.Name)))
            job.Record($"DRS rule {name} has no confirmed ownership record. Review manually in vCenter.");
        if (owned.All(r => r.Removed)) return;
        if (vm is not ISeparation rules) throw new SafeError("DRS integration unavailable.");

        var groups = nodes.Where(n => n.Control ? plan.SeparateControls : plan.Group(n)?.SeparateHosts == true)
            .GroupBy(n => n.Group).ToDictionary(g => "separate-" + g.First().Name, g => g.ToArray());
        var present = new HashSet<Guid>();
        foreach (var rule in owned.Where(r => !r.Removed))
        {
            if (!intents.Contains(rule.Name) || !groups.TryGetValue(rule.Name, out var members) ||
                members.Any(n => n.Removed || n.Removing || n.Id == null || n.DiskIdentity == null) ||
                !members.Select(n => n.Id).Order().SequenceEqual(rule.VmIds.Order()) ||
                rule.Compute != plan.Placement.Compute || rule.Uuid == Guid.Empty ||
                owned.Count(r => r.Name == rule.Name || r.Uuid == rule.Uuid) != 1)
                throw new SafeError("Cannot confirm DRS rule ownership. Review recorded VM identities and VM/Host Rules.");
            if (await rules.InspectRule(connection, plan, rule.Name, members, ct, rule) == null) continue;
            if (rule.Removing)
                throw new SafeError($"Removal of DRS rule {rule.Name} is unresolved. Check Recent Tasks, confirm its identity and finish removal manually before retrying.");
            present.Add(rule.Uuid);
        }
        if (present.Count > 0) await rules.CheckRuleAccess(connection, plan, ct);

        for (int i = 0; i < owned.Length; i++)
        {
            var rule = owned[i];
            if (rule.Removed) continue;
            var members = groups[rule.Name];
            if (present.Contains(rule.Uuid))
            {
                await Save(rule with { Removing = true }, $"Removing DRS rule {rule.Name} · {rule.Uuid}");
                await rules.RemoveRule(connection, plan, rule, members, ct);
            }
            if (await rules.InspectRule(connection, plan, rule.Name, members, ct, rule) != null)
                throw new SafeError($"Cannot confirm removal of DRS rule {rule.Name}. Inspect Recent Tasks and VM/Host Rules.");
            await Save(rule with { Removing = false, Removed = true }, $"Confirmed DRS rule absent · {rule.Name}");

            async Task Save(DrsRule updated, string step)
            {
                ct.ThrowIfCancellationRequested();
                owned[i] = updated;
                job.Plan = job.Plan with { OwnedRules = owned };
                job.Step = step;
                job.Record(step);
                Audit.Step(db, job, "teardown", step);
                await db.SaveChangesAsync(ct);
            }
        }
    }
}
