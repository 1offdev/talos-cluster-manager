using System.Text.RegularExpressions;

namespace Manager;

public record PoolRequest(string Name, string Parent, string? Id = null, bool Creating = false)
{
    public void Validate(Placement placement)
    {
        if (!Regex.IsMatch(Name, @"\A[a-zA-Z0-9][a-zA-Z0-9 _.-]{0,79}\z") || Name != Name.Trim())
            throw new SafeError("Enter a single child pool name of up to 80 letters, numbers, spaces, dots, underscores or hyphens. Start with a letter or number.");
        if (placement.Pool != (Id ?? Parent) || !Regex.IsMatch(Parent, @"\AResourcePool:[a-zA-Z0-9_-]+\z"))
            throw new SafeError("The selected resource pool changed. Refresh inventory.");
    }
}

public interface IChildPools
{
    Task<string?> InspectPool(Connection c, Placement p, PoolRequest request, CancellationToken ct);
    Task CreatePool(Connection c, Placement p, PoolRequest request, CancellationToken ct);
}

public sealed partial class Vmware : IChildPools
{
    public async Task<string?> InspectPool(Connection c, Placement p, PoolRequest request, CancellationToken ct)
    {
        request.Validate(p);
        if (await PlacementAccess.Load(stores, p.Datacenter.Split('/')[0], c.Username, ct) != null)
            throw new SafeError("Use a resource pool assigned by your vCenter administrator.");
        var vc = new Govc(tools, c, ct);
        var dc = Datacenter(p, await vc.Instance());
        var pools = await vc.List("p", dc, "parent", "owner", "name");
        if (!pools.Any(x => x.Id == request.Parent && x.Ref("owner") == p.Compute)) throw Stale();
        var matches = pools.Where(x => x.Ref("parent") == request.Parent &&
            string.Equals(x.Text("name"), request.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0) return null;
        if (matches.Length != 1 || matches[0].Text("name") != request.Name ||
            !matches[0].Id.StartsWith("ResourcePool:") || matches[0].Ref("owner") != p.Compute)
            throw new SafeError("A conflicting resource pool exists. Check the exact name and parent in vCenter.");
        if (request.Id == null)
        {
            var child = await vc.Read(matches[0].Id, "vm", "resourcePool");
            if (child.Items("vm").Any() || child.Items("resourcePool").Any())
                throw new SafeError("Child resource pool is occupied. Check the pool contents and resolve the conflict before retrying.");
        }
        return matches[0].Id;
    }

    public async Task CreatePool(Connection c, Placement p, PoolRequest request, CancellationToken ct)
    {
        if (request.Id != null || await InspectPool(c, p, request, ct) != null)
            throw new SafeError("A child pool already exists. Use an existing pool or choose a different name.");
        var vc = new Govc(tools, c, ct);
        var dc = Datacenter(p, await vc.Instance());
        await Require(vc, await Roles(vc), p.Pool, "Resource.CreatePool");
        await vc.Run(["pool.create", "-dc", dc, request.Parent + "/" + request.Name]);
    }
}

public sealed partial class Dispatcher
{
    private async Task<Plan> ResolvePool(Connection c, Job job, Func<string, Task> checkpoint, CancellationToken ct)
    {
        var plan = job.Plan;
        if (plan.NewPool is not { } request) return plan;
        if (vm is not IChildPools pools) throw new SafeError("Resource pool creation is unavailable.");
        await checkpoint("Checking child resource pool · " + request.Name);
        var found = await pools.InspectPool(c, plan.Placement, request, ct);
        if (request.Id != null)
        {
            if (found != request.Id) throw new SafeError("Restore the original child resource pool under the selected parent before retrying.");
            return plan;
        }
        if (!request.Creating)
        {
            if (found != null) throw new SafeError("The requested child pool already exists. Resolve the naming conflict in vCenter before retrying.");
            await vm.Preflight(c, plan.Target(), job.Nodes, ct);
            job.Plan = plan with { NewPool = request with { Creating = true } };
            await checkpoint("Creating resource pool · " + request.Name);
            await pools.CreatePool(c, plan.Placement, request, ct);
            found = await pools.InspectPool(c, plan.Placement, request, ct);
        }
        if (found == null)
            throw new SafeError("Pool creation outcome is unknown.");
        job.Plan = plan with
        {
            Placement = plan.Placement with { Pool = found },
            NewPool = request with { Id = found, Creating = false }
        };
        await checkpoint($"Using resource pool {request.Name} · {found}");
        return job.Plan;
    }
}
