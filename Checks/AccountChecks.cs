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
        await Denied(() => service.GitOpsFleet());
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
        member.Revision = Guid.NewGuid().ToString("N");
        await db.SaveChangesAsync();
        await Denied(() => service.Retry(1));
        Console.WriteLine("PASS account scopes, cross-cluster denial, permitted retry, admin-only settings and circuit revocation");
    }
}
