using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using System.Text.RegularExpressions;


namespace Manager;

public partial class ConsoleService(IDbContextFactory<Store> factory, AuthenticationStateProvider auth,
    Sessions sessions, Vault vault, IVmware vm, Dispatcher dispatcher, ClusterMonitor monitor, Scratch scratch, ITalos talos, ObservationMonitor observations)
{
    async Task<Store> Authorized()
    {
        // Resolve each operation afresh and check server-side revocation, without caching circuit identity.
#pragma warning disable BL0013
        if (!sessions.Valid((await auth.GetAuthenticationStateAsync()).User))
            throw new SafeError("Session expired. Sign in again.");
#pragma warning restore BL0013
        return await factory.CreateDbContextAsync();
    }

    public async Task<bool> Configured()
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.Admins.AnyAsync();
    }

    public async Task<Connection?> Saved()
    {
        await using var db = await Authorized();
        var admin = await db.Admins.SingleAsync();
        return admin.Credentials == null ? null : vault.Read(admin) with { Password = "" };
    }

    private Connection? Previous(Admin admin)
    {
        try { return admin.Credentials == null ? null : vault.Read(admin); }
        catch (System.Security.Cryptography.CryptographicException) { return null; }
    }

    async Task<Connection> Resolve(Connection c)
    {
        await using var db = await Authorized();
        if (!Uri.TryCreate(c.Url, UriKind.Absolute, out var url) || url.Scheme != "https" ||
            url.UserInfo != "" || url.PathAndQuery != "/" || url.Fragment != "" || string.IsNullOrWhiteSpace(c.Username))
            throw new SafeError("Enter an HTTPS vCenter origin and username.");
        var admin = await db.Admins.SingleAsync();
        var previous = Previous(admin);
        if (previous != null && previous.Url != c.Url && await db.Jobs.AnyAsync())
            throw new SafeError("Existing deployments are bound to the saved vCenter URL.");
        if (c.Password != "") return c;
        if (previous == null || previous.Url != c.Url || previous.Username != c.Username || previous.CaPem != c.CaPem)
            throw new SafeError("Enter the password when changing server, trust or username.");
        return previous;
    }

    public async Task<Inventory> Test(Connection c) => await vm.Discover(await Resolve(c), new(), CancellationToken.None);

    public async Task Save(Connection c)
    {
        c = await Resolve(c);
        var inventory = await Test(c);
        await using var db = await Authorized();
        await using var transaction = await db.Database.BeginTransactionAsync();
        var admin = await db.Admins.SingleAsync();
        if (await db.Jobs.AnyAsync())
        {
            var original = Previous(admin);
            if (original != null && original.Url != c.Url) throw new SafeError("Deployment endpoint changed. Refresh.");
            if (original == null && (await db.Jobs.Select(j => j.Intent).ToArrayAsync())
                .Any(intent => !inventory.Datacenters.Any(dc => dc.Id == JsonSerializer.Deserialize<Plan>(intent)!.Placement.Datacenter)))
                throw new SafeError("Cannot verify all recorded datacenters on this vCenter. Restore the original connection and permissions.");
        }
        admin.Credentials = vault.Seal("vcenter", JsonSerializer.Serialize(c));
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    public async Task<Inventory> Discover(Placement p)
    {
        await using var db = await Authorized();
        return await vm.Discover(vault.Read(await db.Admins.SingleAsync()), p, CancellationToken.None);
    }

    public async Task<Plan> Preflight(Plan plan)
    {
        await using var db = await Authorized();
        if (!Regex.IsMatch(plan.Name, @"\A[a-z][a-z0-9-]{1,30}[a-z0-9]\z"))
            throw new SafeError("Use 3–32 lowercase letters, digits or hyphens. Start with a letter and end with a letter or digit.");
        if (plan.NewPool is { } pool)
        {
            pool.Validate(plan.Placement);
            if (pool.Id != null || pool.Creating || vm is not IChildPools)
                throw new SafeError("Select an existing pool or request a new child pool.");
        }
        if (plan.Imported || plan.Upgrade != null) throw new SafeError("Imported clusters are read-only.");
        Topology.Validate(plan);
        Release.Validate(plan);
        VipPool.Validate(plan.Vip);
        var completed = await db.Jobs.Where(j => j.Status == "Complete" && j.Kubeconfig != null).Select(j => j.Id).ToListAsync();
        await Task.WhenAll(completed.Select(id => monitor.Read(id, CancellationToken.None)));
        await VipPool.RequirePlan(db, plan, monitor.Latest());
        if (plan.ControlCpu is < 2 or > 64 || plan.WorkerCpu is < 2 or > 64 ||
            plan.ControlRam is < 4 or > 256 || plan.WorkerRam is < 4 or > 256 || plan.Disk is < 50 or > 2048)
            throw new SafeError("Check CPU, memory and disk limits.");
        if (await db.Jobs.AnyAsync(j => j.Name == plan.Name || j.Vip == plan.Vip)) throw Duplicate();
        var c = vault.Read(await db.Admins.SingleAsync());
        var folder = await vm.Folder(c, plan.Placement, plan.Folder?.Name ?? plan.Name, CancellationToken.None);
        plan = plan with { Folder = folder };
        await vm.Preflight(c, plan.Target(), Topology.Nodes(plan), CancellationToken.None);
        return plan;
    }

    static SafeError Duplicate() => new("Name or VIP already reserved. Open the existing deployment.");

    public async Task<int> Deploy(Plan plan, bool acceptOccupied, bool acceptPool = false, bool acceptOverrides = false)
    {
        if (plan.Groups?.Any(g => g.Folder != null) == true && !acceptOverrides)
            throw new SafeError("Confirm reuse of existing group folders.");
        if (plan.NewPool != null && !acceptPool)
            throw new SafeError("Confirm creation of the child resource pool before deploying.");
        if (await Preflight(plan) != plan)
            throw new SafeError("The VM folder changed. Edit settings and run preflight again.");
        if (plan.Folder!.Occupied && !acceptOccupied)
            throw new SafeError("Confirm use of the non-empty folder before deploying.");
        await using var db = await Authorized();
        await using var transaction = await db.Database.BeginTransactionAsync();
        await VipPool.RequirePlan(db, plan, monitor.Latest());
        var job = new Job { Name = plan.Name, Vip = plan.Vip, Plan = plan, Nodes = Topology.Nodes(plan) };
        db.Jobs.Add(job);
        try { await db.SaveChangesAsync(); }
        catch (DbUpdateException ex) when (ex.InnerException is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 }) { throw Duplicate(); }
        await transaction.CommitAsync();
        return job.Id;
    }

    public async Task<string[]> VipAddresses()
    {
        await using var db = await Authorized();
        return await db.Vips.Select(v => v.Address).ToArrayAsync();
    }

    public async Task<int> AddVips(string text)
    {
        await using var db = await Authorized();
        return await VipPool.Add(db, text);
    }

    public async Task RemoveVip(string address)
    {
        await using var db = await Authorized();
        await using var tx = await db.Database.BeginTransactionAsync();
        await VipPool.RequireAvailable(db, address, monitor.Latest());
        await db.Vips.Where(v => v.Address == address).ExecuteDeleteAsync();
        await tx.CommitAsync();
    }

    public async Task<Readiness?> ReadinessFor(int id, CancellationToken ct)
    {
        await using var db = await Authorized();
        return await monitor.Read(id, ct);
    }

    public async Task<Job[]> Jobs()
    {
        await using var db = await Authorized();
        // Keep sealed credentials and machine configs out of long-lived circuit state.
        return await db.Jobs.AsNoTracking().OrderByDescending(j => j.Id)
            .Select(j => new Job
            {
                Id = j.Id,
                Name = j.Name,
                Vip = j.Vip,
                Intent = j.Intent,
                Resources = j.Resources,
                Journal = j.Journal,
                Updated = j.Updated,
                Status = j.Status,
                Step = j.Step,
                Error = j.Error,
                Importing = j.Importing,
                HasKubeconfig = j.Kubeconfig != null,
                HasTalosconfig = j.Talosconfig != null
            }).ToArrayAsync();
    }

    public async Task Destroy(Job reviewed, string confirmation)
    {
        await using var db = await Authorized();
        var job = await db.Jobs.SingleAsync(j => j.Id == reviewed.Id);
        if (!job.CanDestroy || confirmation != job.Name || job.Status != reviewed.Status ||
            job.Resources != reviewed.Resources || job.Intent != reviewed.Intent || job.Updated != reviewed.Updated)
            throw new SafeError("Check the cluster name and refresh the deployment before confirming teardown.");
        job.Status = "Teardown queued";
        job.Error = null;
        job.Step = "Waiting for teardown checks";
        job.Record("Administrator confirmed teardown of " + job.Name);
        await db.SaveChangesAsync();
    }

    public async Task Cancel(int id)
    {
        await using var db = await Authorized();
        await dispatcher.Cancel(db, id);
    }

    public async Task Retry(int id)
    {
        await using var db = await Authorized();
        var changed = await db.Jobs.Where(j => j.Id == id && (j.Status == "Paused" || j.Status == "Cancelled"))
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, "Queued").SetProperty(j => j.Error, (string?)null).SetProperty(j => j.Updated, DateTime.UtcNow));
        if (changed == 0) throw new SafeError("Deployment is no longer paused. Refresh its status.");
    }
}
