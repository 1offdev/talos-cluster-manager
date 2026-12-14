using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using System.Text.RegularExpressions;


namespace Manager;

public partial class ConsoleService(IDbContextFactory<Store> factory, AuthenticationStateProvider auth,
    Sessions sessions, Vault vault, IVmware vm, Dispatcher dispatcher, ClusterMonitor monitor, Scratch scratch, ITalos talos, ObservationMonitor observations, ITools machineTools)
{
    private async Task<System.Security.Claims.ClaimsPrincipal> Principal()
    {
        // Re-read the circuit identity for every operation. Never cache permissions on a circuit.
#pragma warning disable BL0013
        return (await auth.GetAuthenticationStateAsync()).User;
#pragma warning restore BL0013
    }

    // Unscoped operations are exclusively for the original administrator.
    private async Task<Store> Authorized()
    {
        if (!sessions.Valid(await Principal())) throw new SafeError("An active administrator session is required.");
        return await factory.CreateDbContextAsync();
    }

    private async Task<Store> Authorized(int id, ClusterAction any)
    {
        await using var guard = await factory.CreateDbContextAsync();
        if (!await ClusterAccess.Allows(guard, sessions, await Principal(), id, any))
            throw new SafeError("Access denied. Check your session and permissions for this cluster.");
        return await factory.CreateDbContextAsync();
    }

    public async Task<bool> Configured()
    {
        await using var db = await factory.CreateDbContextAsync();
        return await db.Admins.AnyAsync();
    }

    private string? selectedEndpoint;

    public async Task<string[]> Endpoints()
    {
        await using var db = await Authorized();
        return vault.Connections(await db.Admins.SingleAsync()).Select(c => c.Url).ToArray();
    }

    public async Task<Connection> SelectEndpoint(string endpoint)
    {
        await using var db = await Authorized();
        var selected = vault.Read(await db.Admins.SingleAsync(), endpoint);
        selectedEndpoint = selected.Url;
        return selected with { Password = "" };
    }

    public async Task<Connection?> Saved()
    {
        await using var db = await Authorized();
        var admin = await db.Admins.SingleAsync();
        return admin.Credentials == null ? null : vault.Read(admin, selectedEndpoint) with { Password = "" };
    }

    private Connection? Previous(Admin admin)
    {
        try { return admin.Credentials == null ? null : vault.Read(admin, selectedEndpoint); }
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
        if (previous != null && previous.Url != c.Url &&
            vault.Connections(admin).Any(existing => new Uri(existing.Url) == url))
            throw new SafeError("This endpoint is already saved. Select it to edit its credentials.");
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
        Connection[] entries;
        try { entries = vault.Connections(admin); }
        catch (System.Security.Cryptography.CryptographicException)
        {
            var plans = (await db.Jobs.Select(j => j.Intent).ToArrayAsync()).Select(x => JsonSerializer.Deserialize<Plan>(x)!);
            if (plans.Any(p => p.VCenter != null && p.VCenter != c.Url ||
                !inventory.Datacenters.Any(dc => dc.Id == p.Placement.Datacenter)))
                throw new SafeError("Cannot verify every vCenter binding. Restore the original protection keys.");
            entries = [];
        }
        var index = Array.FindIndex(entries, e => new Uri(e.Url) == new Uri(c.Url));
        if (index == -1) entries = [.. entries, c];
        else
        {
            if (entries[index].Url != (selectedEndpoint ?? entries[0].Url) || entries[index].Url != c.Url)
                throw new SafeError("This endpoint already exists. Select it before updating credentials.");
            entries[index] = c;
        }
        admin.Credentials = vault.Seal("vcenter", JsonSerializer.Serialize(entries));
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
        selectedEndpoint = c.Url;
    }

    public async Task<Inventory> Discover(Placement p)
    {
        await using var db = await Authorized();
        return await vm.Discover(vault.Read(await db.Admins.SingleAsync(), selectedEndpoint), p, CancellationToken.None);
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
        var c = vault.Read(await db.Admins.SingleAsync(), selectedEndpoint);
        var folder = await vm.Folder(c, plan.Placement, plan.Folder?.Name ?? plan.Name, CancellationToken.None);
        plan = plan with { Folder = folder, VCenter = c.Url };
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
        await using var db = await Authorized(id, ClusterAction.Monitor);
        return await monitor.Read(id, ct);
    }

    public async Task<Job[]> Jobs()
    {
        var user = await Principal();
        if (!sessions.Authenticated(user)) throw new SafeError("Session expired. Sign in again.");
        await using var db = await factory.CreateDbContextAsync();
        var admin = sessions.Valid(user);
        var visible = db.Visible(user);
        if (!admin && !await db.Current(user).AnyAsync()) throw new SafeError("Account changed. Sign in again.");
        // Keep sealed credentials and machine configs out of long-lived circuit state.
        return await db.Jobs.AsNoTracking().Where(j => admin || visible.Any(g => g.JobId == j.Id)).OrderByDescending(j => j.Id)
            .Select(j => new Job
            {
                Id = j.Id,
                Permissions = admin ? ClusterAccess.All : visible.Where(g => g.JobId == j.Id).OrderBy(g => g.AccountId).Select(g => g.Actions).FirstOrDefault(),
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
        await using var db = await Authorized(reviewed.Id, ClusterAction.Destroy);
        await using var transaction = await db.Database.BeginTransactionAsync();
        await IntegrationWorker.RequireIdle(db, reviewed.Id);
        var job = await db.Jobs.SingleAsync(j => j.Id == reviewed.Id);
        if (!job.CanDestroy || confirmation != job.Name || job.Status != reviewed.Status ||
            job.Resources != reviewed.Resources || job.Intent != reviewed.Intent || job.Updated != reviewed.Updated)
            throw new SafeError("Check the cluster name and refresh the deployment before confirming teardown.");
        job.Status = "Teardown queued";
        job.Error = null;
        job.Step = "Waiting for teardown checks";
        job.Record((await Principal()).Identity?.Name + " confirmed teardown of " + job.Name);
        await db.SaveChangesAsync();
        await transaction.CommitAsync();
    }

    public async Task Cancel(int id)
    {
        await using var db = await Authorized(id, ClusterAction.Cancel);
        await dispatcher.Cancel(db, id);
    }

    public async Task Retry(int id)
    {
        await using var db = await Authorized(id, ClusterAction.Retry);
        var changed = await db.Jobs.Where(j => j.Id == id && (j.Status == "Paused" || j.Status == "Cancelled"))
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, "Queued").SetProperty(j => j.Error, (string?)null).SetProperty(j => j.Updated, DateTime.UtcNow));
        if (changed == 0) throw new SafeError("Deployment is no longer paused. Refresh its status.");
    }
}
