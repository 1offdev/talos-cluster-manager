using Manager;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Security.Claims;

internal static class AccountChecks
{
    internal static async Task Seed(string root, bool terminal = false)
    {
        var vault = new Vault(DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(root, "keys")),
            options => options.SetApplicationName("TalosManager")));
        await using var db = new Store(new DbContextOptionsBuilder<Store>()
            .UseSqlite($"Data Source={root}/manager.db").Options);
        await db.Database.EnsureCreatedAsync();
        foreach (var id in new[] { 1, 2 })
        {
            var plan = new Plan($"cluster-{id}", $"192.0.2.{id}", new());
            db.Jobs.Add(new Job
            {
                Id = id,
                Name = plan.Name,
                Vip = plan.Vip,
                Plan = plan,
                Status = terminal && id == 1 ? "Complete" : "Paused",
                Kubeconfig = vault.Seal($"kubeconfig-{id}", terminal ? TerminalChecks.Config : $"kube-{id}"),
                Talosconfig = vault.Seal($"talosconfig-{id}", $"talos-{id}")
            });
        }
        await db.SaveChangesAsync();
    }

    private sealed class Circuit(ClaimsPrincipal user) : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() => Task.FromResult(new AuthenticationState(user));
    }

    internal static async Task Run(string root)
    {
        var path = Directory.CreateDirectory(Path.Combine(root, "users")).FullName;
        await Seed(path);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie();
        services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(path, "keys")));
        services.AddDbContextFactory<Store>(o => o.UseSqlite($"Data Source={path}/manager.db"));
        await using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IDbContextFactory<Store>>();
        await using var db = factory.CreateDbContext();
        await Accounts.Initialize(db);
        var member = new LocalAccount { Name = "reviewer" };
        member.Hash = new Microsoft.AspNetCore.Identity.PasswordHasher<LocalAccount>().HashPassword(member, Guid.NewGuid().ToString());
        db.Accounts.Add(member);
        db.Grants.Add(new ClusterGrant { AccountId = member.Id, JobId = 1, Actions = ClusterAction.View | ClusterAction.Retry });
        await db.SaveChangesAsync();
        var sessions = new Sessions(Path.Combine(path, "token"));
        var http = new DefaultHttpContext { RequestServices = provider };
        await sessions.SignIn(http, null, member);
        var cookie = http.Response.Headers.SetCookie[0]!.Split(';')[0];
        using var scope = provider.CreateScope();
        var next = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        next.Request.Headers.Cookie = cookie;
        var user = (await next.AuthenticateAsync()).Principal!;
        if (!sessions.Authenticated(user) || sessions.Valid(user)) throw new Exception("Member has invalid session role");
        var service = new ConsoleService(factory, new Circuit(user), sessions, null!, null!, null!, null!, null!, null!, null!, null!);
        await AccessWindowChecks.Run(db, member, user, sessions, service);
        var selected = (await service.Jobs()).Single();
        if (selected.Id != 1 || !selected.Allows(ClusterAction.Retry) || selected.Allows(ClusterAction.Destroy))
            throw new Exception("Incorrect scoped permissions.");
        async Task Denied(Func<Task> operation)
        {
            try { await operation(); }
            catch (SafeError e) when (e.Message.StartsWith("Access denied") || e.Message.Contains("administrator session")) { return; }
            throw new Exception("Unexpected access.");
        }
        await Denied(() => service.InspectMachine(selected, "", default));
        await Denied(() => service.InspectRestore(selected.Id, default));
        await Denied(() => service.Saved());
        await Denied(() => service.WorkerInventory(selected.Id, default));
        await Denied(() => service.WorkerPolicies(selected.Id, default));
        await Denied(() => service.SetWorkerPolicy(selected, "", 3, 15, selected.Name, null, default));
        await Denied(() => service.ReviewImport(1));
        await Denied(() => service.ReviewRemoval("https://example.invalid/"));
        await Denied(() => service.RemoveConnection(null!, ""));
        await Denied(() => service.GitOpsFleet());
        await Denied(() => service.PreviewExport(1, null!, null!, default));
        await Denied(() => service.SubmitExport(1, null!, "", null!, "", null));
        await Denied(() => service.VerifyOwner(1, "trivy", "flux", default));
        await Denied(() => service.Publications(1));
        await Denied(() => service.VipAddresses());
        await Denied(() => service.Retry(2));
        await Denied(() => service.Cancel(1));
        await Denied(() => service.ObserveCluster(1, default));
        await Denied(() => service.ObserveLog(1, "node", "service", default));
        foreach (var action in Enum.GetValues<MaintenanceAction>())
            await Denied(() => service.QueueMaintenance(selected, action, null, selected.Name, true));
        await Denied(() => service.QueueUpgrade(selected, "invalid", "", false));
        await Denied(() => service.QueueRollback(selected, "", false, false));
        await Denied(() => service.Destroy(selected, selected.Name));
        await service.Retry(1);
        if ((await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == 1)).Status != "Queued") throw new Exception("Allowed action failed.");
        await db.Jobs.Where(j => j.Id == 2).ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, "Upgrading"));
        var activity = await service.Activity(default);
        if (activity is not [{ JobId: 1, Status: "Queued", Integration: false }])
            throw new Exception("Background activity exceeded assigned cluster access.");
        await db.Jobs.Where(j => j.Id == 2).ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, "Paused"));
        member.Revision = Guid.NewGuid().ToString("N");
        await db.SaveChangesAsync();
        if ((await service.Activity(default)).Length != 0) throw new Exception("Revoked access retained background activity.");
        await Denied(() => service.Retry(1));
        Console.WriteLine("PASS account scopes, cross-cluster denial, permitted retry, admin-only settings and circuit revocation");
        await ConnectionChecks(db, sessions, provider, factory);
    }

    private static async Task ConnectionChecks(Store db, Sessions sessions, IServiceProvider provider, IDbContextFactory<Store> factory)
    {
        using var loginScope = provider.CreateScope();
        var login = new DefaultHttpContext { RequestServices = loginScope.ServiceProvider };
        await sessions.SignIn(login);
        using var scope = provider.CreateScope();
        var request = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        request.Request.Headers.Cookie = login.Response.Headers.SetCookie[0]!.Split(';')[0];
        var user = (await request.AuthenticateAsync()).Principal!;
        var vault = new Vault(provider.GetRequiredService<IDataProtectionProvider>());
        var fixture = new Fixture();
        var service = new ConsoleService(factory, new Circuit(user), sessions, vault, fixture, null!, null!, null!, null!, null!, null!);
        await Profiles.Initialize(db);
        const string first = "https://first.example.invalid/";
        const string second = "https://second.example.invalid/";
        Connection[] entries = [new(first, "first", "fixture"), new(second, "second", "fixture")];
        (await db.Admins.SingleAsync()).Credentials = vault.Seal("vcenter", System.Text.Json.JsonSerializer.Serialize(entries));
        await db.SaveChangesAsync();

        async Task Blocked(EndpointState review, string confirmation)
        {
            try { await service.RemoveConnection(review, confirmation); }
            catch (SafeError) { return; }
            throw new Exception("Unsafe connection removal.");
        }

        var primary = await service.ReviewRemoval(first);
        if (primary.Dependencies.Length != 2) throw new Exception("Lost legacy deployment bindings.");
        primary.Validate("keep");
        try { primary.Validate("replace"); throw new Exception("Allowed unsafe service handoff."); }
        catch (SafeError) { }
        await Blocked(primary, first);
        await service.SelectEndpoint(second);
        var unused = await service.ReviewRemoval(second);
        unused.Validate("replace");
        await Blocked(unused, first);
        var profile = new EnvironmentProfile("Example", new(), 2, 4, 4, 8, 50);
        await Profiles.Save(db, first, profile, null);
        await Profiles.Save(db, second, profile, null);
        await Blocked(unused, second);
        var reviewed = await service.ReviewRemoval(second);
        var job = await db.Jobs.SingleAsync(j => j.Id == 2);
        job.Plan = job.Plan with { VCenter = second };
        await db.SaveChangesAsync();
        await Blocked(reviewed, second);
        job.Status = "Destroyed";
        await db.SaveChangesAsync();
        await service.RemoveConnection(await service.ReviewRemoval(second), second);
        if (!(await service.Endpoints()).SequenceEqual([first]) || (await Profiles.List(db, first)).Length != 1 ||
            (await Profiles.List(db, second)).Length != 0 || await db.Jobs.CountAsync() != 2)
            throw new Exception("Connection removal affected unrelated settings or job history.");
        db.ChangeTracker.Clear();
        var paused = await db.Jobs.SingleAsync(j => j.Id == 1);
        paused.Plan = paused.Plan with { Folder = new("Example", "child") };
        paused.Status = "Paused";
        paused.Nodes = [new("example-cp1", true)];
        paused.Importing = "example-cp1";
        paused.Secrets = vault.Seal("job-1", "fixture");
        var original = paused.Secrets;
        await db.SaveChangesAsync();
        var inspection = await service.ReviewImport(1);
        async Task RejectAttempt(string name)
        {
            try { await service.ConfirmFailedImport(1, inspection, name); }
            catch (SafeError) { return; }
            throw new Exception("Unsafe repeat import.");
        }
        await RejectAttempt("wrong");
        fixture.Vms.Add(inspection.Node, "vm-1");
        await RejectAttempt(inspection.Node);
        fixture.Vms.Clear();
        paused.Record("Another attempt");
        await db.SaveChangesAsync();
        await RejectAttempt(inspection.Node);
        inspection = await service.ReviewImport(1);
        await service.ConfirmFailedImport(1, inspection, inspection.Node);
        await RejectAttempt(inspection.Node);
        var queued = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == 1);
        if (queued.Secrets != original || queued.Importing != null || queued.Status != "Queued" || fixture.Imports != 0)
            throw new Exception("Failed import recovery changed secrets or bypassed the worker.");
        Console.WriteLine("PASS confirmed import recovery, existing VM, stale confirmation, secrets and duplicate protection");
        db.ChangeTracker.Clear();
        await GitExportChecks.Queue(service, db, queued, vault, factory);
        Console.WriteLine("PASS protected legacy and explicit bindings, stale removal, confirmation and endpoint isolation");
    }
}
