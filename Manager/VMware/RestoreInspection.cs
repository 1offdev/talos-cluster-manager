using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Manager;

internal record VmComparison(string Name, string? Id, string? Problem);
internal record RestoreReview(DateTime Checked, VmComparison[] Machines, bool Pending);

internal interface IRestoreInspection
{
    Task<VmComparison[]> CompareInventory(Connection connection, Plan plan, Node[] saved, CancellationToken ct);
}

public sealed partial class Vmware : IRestoreInspection
{
    async Task<VmComparison[]> IRestoreInspection.CompareInventory(Connection connection, Plan plan, Node[] saved, CancellationToken ct)
    {
        VerifyParent(plan.Placement);
        var control = saved.FirstOrDefault(n => n.Control) ?? throw Stale();
        var match = ManagedName.Match(control.Name);
        if (!match.Success || match.Groups["name"].Value != plan.Name || saved.Length > 25 ||
            saved.Select(n => n.Name).Distinct().Count() != saved.Length ||
            saved.Where(n => n.Id != null).GroupBy(n => n.Id).Any(g => g.Count() > 1))
            throw new SafeError("Saved VM names or identifiers are inconsistent. Review the original deployment inventory.");

        // Keep the random deployment suffix. The optional original VM count
        // in a name can be stale after successful worker maintenance.
        var prefix = plan.Name + "-" + match.Groups["suffix"].Value + "-";
        var vc = new Govc(tools, connection, ct);
        var dc = Datacenter(plan.Placement, await vc.Instance());
        var root = string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TALOS_MANAGER_VM_ROOT")) ? dc : plan.Placement.Folder;
        async Task<Dictionary<string, string>> Visible()
        {
            var names = (await vc.List("m", root, "name"))
                .Where(v => v.Text("name").StartsWith(prefix, StringComparison.Ordinal))
                .ToDictionary(v => v.Id, v => v.Text("name"));
            if (names.Count > 50)
                throw new SafeError("Unexpected vCenter search results. Check for duplicate VMs and verify inventory scope.");
            return names;
        }

        var visible = await Visible();
        var rows = new List<VmComparison>();
        foreach (var node in saved)
        {
            ct.ThrowIfCancellationRequested();
            string? problem;
            if (node.Id == null)
                problem = "No VM ID was recorded. Check for an interrupted import.";
            else if (!visible.ContainsKey(node.Id))
                problem = "Recorded ID absent from the visible deployment. Check permissions, moves, renames and removals.";
            else
            {
                var current = await vc.Read(node.Id, ObservationFields);
                try
                {
                    Observe(current, node, plan.Target().ForNode(node), plan.Vip);
                    problem = node.DiskIdentity == null ? "Original disk identity unavailable. Ownership is uncertain." :
                        node.Removed || node.Removing ? "VM still visible during a recorded removal. Check recent tasks." : null;
                }
                catch (SafeError error) { problem = error.Message; }
            }
            rows.Add(new(node.Name, node.Id, problem));
        }
        foreach (var (id, name) in visible.Where(vm => saved.All(n => n.Id != vm.Key)).OrderBy(vm => vm.Value))
        {
            rows.Add(new(name, id, saved.Any(n => n.Name == name)
                ? "Same name, different VM ID. Check for replacement or duplication."
                : "Unrecorded VM with this deployment prefix. Check worker changes and failed imports."));
        }
        if (!visible.ToHashSet().SetEquals(await Visible()))
            throw new SafeError("VM inventory changed during inspection. Wait for vCenter tasks to settle and check again.");
        return rows.ToArray();
    }
}

public partial class ConsoleService
{
    internal async Task<RestoreReview> InspectRestore(int id, CancellationToken token)
    {
        await using var db = await Authorized();
        if (vm is not IRestoreInspection inventory) throw new SafeError("vCenter inspection unavailable.");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromMinutes(2));
        var ct = limit.Token;
        var admin = await db.Admins.AsNoTracking().SingleAsync(ct);
        var job = await db.Jobs.Where(j => j.Id == id && j.Status != "Destroyed")
            .Select(j => new { j.Intent, j.Resources, j.Status, j.Importing }).SingleOrDefaultAsync(ct)
            ?? throw new SafeError("Refresh the cluster list before inspecting inventory.");
        var plan = JsonSerializer.Deserialize<Plan>(job.Intent)!;
        var saved = JsonSerializer.Deserialize<Node[]>(job.Resources)!;
        var connection = vault.Read(admin, plan.VCenter);
        await InventorySlots.WaitAsync(ct);
        VmComparison[] rows;
        try { rows = await inventory.CompareInventory(connection, plan, saved, ct); }
        finally { InventorySlots.Release(); }

        await using var current = await Authorized();
        if (!await current.Jobs.AnyAsync(j => j.Id == id && j.Intent == job.Intent && j.Resources == job.Resources &&
            j.Status == job.Status && j.Importing == job.Importing && current.Admins.Any(a => a.Credentials == admin.Credentials), ct))
            throw new SafeError("Saved cluster or connection changed. Refresh and check again.");
        return new(DateTime.UtcNow, rows, job.Status != "Complete" || job.Importing != null || plan.Maintenance != null ||
            plan.Upgrade != null || saved.Count(n => n.Control) != plan.ControlCount || saved.Count(n => !n.Control) != plan.TotalWorkers);
    }
}
