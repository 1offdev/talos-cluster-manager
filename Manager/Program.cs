using Manager;
using Manager.Components;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using System.Text;
using System.Threading.RateLimiting;

await ManagerHost.Run(args);

public static class ManagerHost
{
    public static async Task Run(string[] args, Action<IServiceCollection>? configure = null)
    {
        if (args.FirstOrDefault() is "--verify-etcd" or "--fetch-etcd")
        {
            Environment.ExitCode = await EtcdOperator.Run(args);
            return;
        }
        if (args is ["--healthcheck"])
        {
            using var client = new HttpClient(new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(4) };
            try
            {
                using var response = await client.GetAsync("http://127.0.0.1:5080/healthz");
                Environment.ExitCode = response.IsSuccessStatusCode ? 0 : 1;
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { Environment.ExitCode = 1; }
            return;
        }
        var tools = Toolchain.Current;
        var check = args is ["--check-tools"];
        var repair = args is ["--install-tools"];
        await tools.Prepare(!check, repair, CancellationToken.None);
        if (!tools.Ready)
            Console.Error.WriteLine($"Manager tools unavailable. {tools.Problem} Deployment processing is suspended.");
        if (check || repair || args is ["--ensure-tools"])
        {
            Console.WriteLine(tools.Root);
            if (tools.Ready)
                foreach (var pin in tools.Pins) Console.WriteLine($"{pin.Name} {pin.Version} verified");
            else Environment.ExitCode = 1;
            return;
        }
        var applicationName = typeof(App).Assembly.GetName().Name!;
        var buildManifest = Path.Combine(AppContext.BaseDirectory, $"{applicationName}.staticwebassets.runtime.json");
        var fromBuild = File.Exists(buildManifest);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ApplicationName = applicationName,
            ContentRootPath = fromBuild ? null : AppContext.BaseDirectory
        });

        // MapStaticAssets supplies the routes. Unpublished builds also need the
        // runtime file providers for compressed assets and framework packages.
        // Development loads them automatically. Published files live in wwwroot.
        if (fromBuild && !builder.Environment.IsDevelopment())
            builder.WebHost.UseStaticWebAssets();

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var root = Environment.GetEnvironmentVariable("TALOS_MANAGER_HOME") ?? Path.Combine(home, ".local/share/talos-manager");
        var keys = Environment.GetEnvironmentVariable("TALOS_MANAGER_KEYS") ?? Path.Combine(home, ".config/talos-manager/keys");
        foreach (var path in new[] { root, keys })
        {
            Directory.CreateDirectory(path);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        using var instance = File.Open(Path.Combine(root, "instance.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        if (args.FirstOrDefault() == "--recover")
        {
            await RecoveryKit.Run(root, keys, args);
            return;
        }
        var operations = new OperationLog(root);
        builder.Services.AddSingleton(operations);
        builder.Logging.ClearProviders().AddProvider(new SafeLogProvider(operations)).SetMinimumLevel(LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.None);
        KeychainRepository.Configure(builder.Services.AddDataProtection().SetApplicationName("TalosManager"),
            new DirectoryInfo(keys), Environment.GetEnvironmentVariable("TALOS_MANAGER_KEYCHAIN"),
            OperatingSystem.IsMacOS() ? new MacKeychain() : null);
        builder.Services.AddDbContextFactory<Store>(o => o.UseSqlite($"Data Source={Path.Combine(root, "manager.db")}"));
        var sessions = new Sessions(Path.Combine(root, "setup-token"));
        builder.Services.AddSingleton(sessions);
        builder.Services.AddSingleton<IPasswordHasher<Admin>, PasswordHasher<Admin>>();
        builder.Services.AddSingleton<IPasswordHasher<LocalAccount>, PasswordHasher<LocalAccount>>();
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o =>
        {
            o.Events.OnSigningIn = c => sessions.RecordSignIn(c.HttpContext, c.Principal!);
            o.Cookie.Name = "TalosManager";
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.LoginPath = "/login";
            o.SlidingExpiration = false;
            o.Events.OnValidatePrincipal = async c =>
            {
                var user = c.Principal!;
                if (!sessions.Authenticated(user) ||
                    (!sessions.Valid(user) && !await c.HttpContext.RequestServices.GetRequiredService<Store>().Current(user).AnyAsync()))
                    c.RejectPrincipal();
            };
            o.Events.OnRedirectToAccessDenied = c =>
            {
                c.Response.StatusCode = StatusCodes.Status403Forbidden;
                return Task.CompletedTask;
            };
        });
        builder.Services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = 429;
            o.AddFixedWindowLimiter("terminal", l => { l.Window = TimeSpan.FromMinutes(1); l.PermitLimit = 90; });
            o.AddFixedWindowLimiter("directory-search", l => { l.Window = TimeSpan.FromMinutes(1); l.PermitLimit = 30; });
            o.AddFixedWindowLimiter("account-changes", l => { l.Window = TimeSpan.FromMinutes(1); l.PermitLimit = 15; });
            o.AddPolicy("password-change", context => RateLimitPartition.GetFixedWindowLimiter(
                context.User.Identity?.Name ?? "anonymous:login",
                _ => new FixedWindowRateLimiterOptions { Window = TimeSpan.FromMinutes(1), PermitLimit = 5 }));
            o.AddFixedWindowLimiter("signin", l => { l.Window = TimeSpan.FromMinutes(1); l.PermitLimit = 8; });
        });
        builder.Services.AddManagerPasskeys();
        builder.Services.AddManagerSso();
        builder.Services.AddManagerBackups();
        builder.Services.AddAuthorization();
        builder.Services.AddCascadingAuthenticationState();
        builder.Services.AddRazorComponents().AddInteractiveServerComponents();
        builder.Services.AddSingleton<Vault>();
        builder.Services.AddSingleton<ITools, Tools>();
        builder.Services.AddSingleton<ReleaseCatalog>();
        builder.Services.AddSingleton(sp => new ManagerUpdates(sp.GetRequiredService<IHttpClientFactory>(), root, ReleaseSource.Manager.Current));
        builder.Services.AddHostedService(sp => sp.GetRequiredService<ManagerUpdates>());
        builder.Services.AddHttpClient("ReleaseMetadata", client =>
        {
            client.BaseAddress = new Uri("https://api.github.com/");
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Talos-Cluster-Manager");
            client.MaxResponseContentBufferSize = 5 * 1024 * 1024;
            client.Timeout = TimeSpan.FromSeconds(10);
        }).ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            UseCookies = false,
            AllowAutoRedirect = false
        }).RemoveAllLoggers();
        ImageFactory.Register(builder.Services);
        IntegrationAssets.Register(builder.Services);
        builder.Services.AddSingleton(sp => new ArtifactStore(root, Path.Combine(home, ".cache", "talos-manager"),
            sp.GetRequiredService<Vault>(), operations));
        builder.Services.AddHostedService(sp => sp.GetRequiredService<ArtifactStore>());
        builder.Services.AddSingleton(sp => new OvaUpload(store: sp.GetRequiredService<ArtifactStore>()));
        builder.Services.AddSingleton<IVmware, Vmware>();
        builder.Services.AddSingleton<ITalos>(sp => new TalosEngine(sp.GetRequiredService<ITools>(),
            sp.GetRequiredService<IHttpClientFactory>()) { Artifacts = sp.GetRequiredService<ArtifactStore>() });
        builder.Services.AddScoped<ConsoleService>();
        builder.Services.AddScoped<HelpContext>();
        builder.Services.AddSingleton(sp => new Granite(root, sessions, sp.GetRequiredService<IDbContextFactory<Store>>(),
            sp.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping));
        builder.Services.AddSingleton<ClusterMonitor>();
        builder.Services.AddSingleton<ObservationMonitor>();
        if (tools.Ready) builder.Services.AddHostedService<MonitoringWorker>();
        if (tools.Ready) builder.Services.AddHostedService<WorkerAutoscaler>();
        if (tools.Ready) builder.Services.AddHostedService<IntegrationWorker>();
        if (tools.Ready) builder.Services.AddHostedService<PublicationWorker>();
        builder.Services.AddSingleton<Dispatcher>();
        builder.Services.AddSingleton<MachineConfig>();
        if (tools.Ready) builder.Services.AddHostedService<MachineWorker>();
        if (tools.Ready) builder.Services.AddHostedService(sp => sp.GetRequiredService<Dispatcher>());
        var work = Path.Combine(root, "scratch");
        Directory.CreateDirectory(work);
        foreach (var path in Directory.GetDirectories(work, "talos-job-*")) Directory.Delete(path, true);
        builder.Services.AddSingleton(new Scratch(work));
        configure?.Invoke(builder.Services);
        var app = builder.Build();
        app.UseOperationLog(operations);
        app.UseManagerProxy();
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<Store>();
            await db.Database.EnsureCreatedAsync();
            await VipPool.Initialize(db);
            await ObservationMonitor.Initialize(db);
            await IntegrationWorker.Initialize(db);
            await WorkerPolicy.Initialize(db);
            await Profiles.Initialize(db);
            await SetupEndpoints.Initialize(db);
            await MachineLedger.Initialize(db);
            await Accounts.Initialize(db);
            await ManagerBackups.Initialize(db);
            await sessions.Initialize(db);
            await Passkeys.Initialize(db);
            await Audit.Initialize(db);
            await app.Services.GetRequiredService<SingleSignOn>().Initialize(db);
        }
        app.Use(async (ctx, next) =>
        {
            ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
            ctx.Response.Headers.XFrameOptions = "DENY";
            ctx.Response.Headers.XContentTypeOptions = "nosniff";
            ctx.Response.Headers.CacheControl = "no-cache, no-store";
            ctx.Response.Headers.Pragma = "no-cache";
            await next();
        });
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseRateLimiter();
        app.UseAntiforgery();
        app.MapPost("/sources/upload/{id}", ArtifactStore.Upload).RequireAuthorization(p => p.RequireRole("Administrator")).RequireRateLimiting("account-changes");
        app.MapPost("/images/{id:int}/ova", OvaUpload.Handle).RequireAuthorization(p => p.RequireRole("Administrator")).RequireRateLimiting("account-changes");
        app.MapPost("/backups/etcd", EtcdRecovery.Download).RequireAuthorization(p => p.RequireRole("Administrator")).RequireRateLimiting("account-changes");
        app.MapPost("/backups/kit", RecoveryKit.Download).RequireAuthorization(p => p.RequireRole("Administrator")).RequireRateLimiting("account-changes");
        app.MapPost("/terminal/dashboard/{id:int}", TalosDashboard.Run).RequireAuthorization(p => p.RequireRole("Administrator", "ClusterAdministrator")).RequireRateLimiting("terminal");
        app.MapPost("/terminal/dashboard/{id:int}/navigate", TalosDashboard.Navigate).RequireAuthorization(p => p.RequireRole("Administrator", "ClusterAdministrator")).RequireRateLimiting("terminal");
        app.MapPost("/terminal/run", TerminalEndpoint.Run).RequireAuthorization(p => p.RequireRole("Administrator", "ClusterAdministrator")).RequireRateLimiting("terminal");
        app.MapManagerPasskeys();
        app.MapManagerSso();
        app.MapPost("/vcenter-setup/run", SetupEndpoints.Handle).RequireAuthorization(p => p.RequireRole("Administrator")).RequireRateLimiting("account-changes");
        app.MapPost("/security/groups", AccessGroups.Save).RequireAuthorization(p => p.RequireRole("Administrator")).RequireRateLimiting("account-changes");
        app.MapPost("/security/accounts", Accounts.Save).RequireAuthorization(p => p.RequireRole("Administrator")).RequireRateLimiting("account-changes");
        app.MapPost("/session", sessions.Login).RequireRateLimiting("signin");
        app.MapPost("/logout", sessions.Logout).RequireAuthorization();
        app.MapPost("/security/password", sessions.ChangePassword).RequireAuthorization().RequireRateLimiting("password-change");
        app.MapPost("/security/revoke-session", sessions.RevokeOne).RequireAuthorization().RequireRateLimiting("account-changes");
        app.MapPost("/security/revoke-others", sessions.RevokeOthers).RequireAuthorization().RequireRateLimiting("account-changes");
        app.MapGet("/template/{id:int}", async Task<IResult> (HttpContext ctx, int id, Store db) =>
        {
            if (!sessions.Valid(ctx.User)) return Results.NotFound();
            var job = await db.Jobs.FindAsync(id);
            if (job == null || job.Plan.Imported) return Results.NotFound();
            var template = ClusterTemplate.From(job.Plan).Export();
            await Audit.Write(db, "admin", "Download", "Issued YAML template", id);
            return Results.File(Encoding.UTF8.GetBytes(template), "application/yaml", job.Plan.Name + ".yaml");
        }).RequireAuthorization();
        app.MapGet("/download/{id:int}/{kind}", async Task<IResult> (HttpContext ctx, int id, string kind, Store db, Vault vault) =>
        {
            var action = kind switch
            {
                "kubeconfig" => ClusterAction.DownloadKubeconfig,
                "talosconfig" => ClusterAction.DownloadTalosconfig,
                _ => ClusterAction.None
            };
            await using var transaction = await db.Database.BeginTransactionAsync(ctx.RequestAborted);
            if (action == ClusterAction.None || !await ClusterAccess.Allows(db, sessions, ctx.User, id, action))
            {
                if (action != ClusterAction.None)
                    await Audit.Write(db, ctx.User.Identity!.Name!, "Download", $"Denied {kind}", id);
                await transaction.CommitAsync(ctx.RequestAborted);
                return Results.NotFound();
            }
            var job = await db.Jobs.FindAsync(id);
            string? data = kind switch { "kubeconfig" => job?.Kubeconfig, "talosconfig" => job?.Talosconfig, _ => null };
            if (data == null) return Results.NotFound();
            try
            {
                var contents = Encoding.UTF8.GetBytes(vault.Open(kind + "-" + id, data));
                await Audit.Write(db, ctx.User.Identity!.Name!, "Download", $"Issued {kind}", id);
                await transaction.CommitAsync(ctx.RequestAborted);
                return Results.File(contents, "application/octet-stream", kind);
            }
            catch (System.Security.Cryptography.CryptographicException)
            {
                return Results.Conflict("Cannot decrypt this download. Restore the original protection keys or use Recovery with a talosconfig backup.");
            }
        }).RequireAuthorization();
        app.MapGet("/audit/export", AuditFilter.Export).RequireAuthorization(p => p.RequireRole("Administrator")).RequireRateLimiting("account-changes");
        app.MapGet("/diagnostics/{id:int}", SupportBundle.Download).RequireAuthorization(p => p.RequireRole("Administrator")).RequireRateLimiting("account-changes");
        app.MapGet("/healthz", () => Results.StatusCode(tools.Ready ? 200 : 503));
        app.MapStaticAssets();
        app.MapRazorComponents<App>().AddInteractiveServerRenderMode();
        await app.RunAsync();
    }
}
