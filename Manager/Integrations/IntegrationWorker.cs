using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace Manager;

public record IntegrationState(string App, string Version, string Status, string Message, long Changed)
{
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public IntegrationHealth? Health { get; init; }

    // Older records included a generic partial-install warning even on a failed download.
    internal bool DownloadFailed => Status == "Paused" && (Message.StartsWith(ReleaseDownloadError.Prefix, StringComparison.Ordinal)
        || Message.StartsWith("Cannot download the pinned GitHub release.", StringComparison.Ordinal)
        || Message.StartsWith("Release digest mismatch.", StringComparison.Ordinal));
}

internal sealed partial class IntegrationWorker
{
    internal static async Task Initialize(Store db)
    {
        await PublicationWorker.Initialize(db);
        await GitOwnership.Initialize(db);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS Integrations (
                JobId INTEGER NOT NULL, App TEXT NOT NULL, Version TEXT NOT NULL, Status TEXT NOT NULL,
                Message TEXT NOT NULL, Changed INTEGER NOT NULL, Settings TEXT, PRIMARY KEY(JobId,App)
            );
            CREATE UNIQUE INDEX IF NOT EXISTS IX_OneInstall ON Integrations(JobId) WHERE Status IN ('Queued','Running');
            """);
    }

    internal static async Task RequireIdle(Store db, int jobId)
    {
        await Initialize(db);
        if (await db.Database.SqlQuery<int>($"SELECT JobId AS Value FROM Integrations WHERE JobId={jobId} AND Status IN ('Queued','Running')").AnyAsync())
            throw new SafeError("Wait for the integration installation to finish.");
    }
}

public partial class ConsoleService
{
    public async Task<IntegrationState[]> IntegrationHistory(int id)
    {
        await using var db = await Authorized();
        var history = await db.Database.SqlQuery<IntegrationState>($"""
            SELECT App,Version,Status,Message,Changed FROM Integrations WHERE JobId={id} ORDER BY Changed DESC
            """).ToArrayAsync();
        return history.Select(entry => entry with { Health = observations.LatestIntegration(id, entry) }).ToArray();
    }

    public async Task Install(int id, string app, IntegrationOptions settings, string confirmation)
    {
        await using var db = await Authorized();
        await IntegrationWorker.Queue(db, vault, id, app, settings, confirmation);
    }
}

internal sealed partial class IntegrationWorker(IDbContextFactory<Store> factory, Vault vault, ITools tools, Scratch scratch,
    IHttpClientFactory http, ILogger<IntegrationWorker> logger, OperationLog? log = null, ArtifactStore? artifacts = null) : BackgroundService
{
    private static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    private const string Interrupted = "Interrupted. Inspect namespaces, CRDs, secrets and release state before any new installation. No changes were undone.";

    internal static async Task Queue(Store db, Vault vault, int id, string app, IntegrationOptions settings, string confirmation)
    {
        var selected = AddOn.Get(app);
        await using var transaction = await db.Database.BeginTransactionAsync();
        var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == id);
        if (confirmation != job.Name) throw new SafeError("Type the exact cluster name to approve installation.");
        await RequireIdle(db, id);
        if (await db.Database.SqlQuery<int>($"""
            SELECT JobId AS Value FROM GitPublications WHERE JobId={id} AND App={app} AND State IN ('Queued','Running')
            """).AnyAsync()) throw new SafeError("Wait for the draft pull request and check GitOps ownership.");
        settings.Validate(selected, job);
        foreach (var controller in selected.Dependencies)
        {
            if (!await db.Database.SqlQuery<int>($"SELECT JobId AS Value FROM Integrations WHERE JobId={id} AND App={controller} AND Status='Installed'").AnyAsync())
                throw new SafeError($"Install {AddOn.Get(controller).Label} first.");
        }
        if (app is "csi" or "cpi")
        {
            var url = new Uri(vault.Read(await db.Admins.SingleAsync(), job.Plan.VCenter).Url);
            if (url.Port != 443 || url.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4))
                throw new SafeError("The vCenter service must use a DNS name or IPv4 on port 443.");
            settings = settings with { Target = url.Host };
        }
        var saved = vault.Seal($"integration-{id}-{app}", JsonSerializer.Serialize(settings));
        var changed = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO Integrations (JobId,App,Version,Status,Message,Changed,Settings)
            VALUES ({id},{app},{selected.Version},'Queued','Awaiting background installer',{Now},{saved})
            ON CONFLICT(JobId,App) DO UPDATE SET Version=excluded.Version, Status='Queued', Message=excluded.Message,
                Changed=excluded.Changed, Settings=excluded.Settings WHERE Integrations.Status='Paused'
            """);
        if (changed != 1) throw new SafeError("This integration already has an installation record.");
        await transaction.CommitAsync();
    }

    internal static async Task PauseRestored(Store db)
    {
        await Initialize(db);
        await PublicationWorker.Pause(db, true);
        await db.Database.ExecuteSqlAsync($"""
            UPDATE Integrations SET Status='Paused', Settings=NULL, Message={Interrupted}, Changed={Now}
            WHERE Status IN ('Queued','Running')
            """);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using (var db = await factory.CreateDbContextAsync(stoppingToken))
        {
            var interrupted = await db.Database.ExecuteSqlAsync($"""
                UPDATE Integrations SET Status='Paused', Message={Interrupted}, Settings=NULL, Changed={Now}
                WHERE Status='Running'
                """, stoppingToken);
            if (interrupted != 0) log?.Write(LogLevel.Warning, "Integrations", Interrupted);
        }
        var unavailable = false;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        do
        {
            try
            {
                await RunOne(stoppingToken);
                if (unavailable) log?.Write(LogLevel.Information, "Integrations", "Integration queue recovered.");
                unavailable = false;
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                if (!unavailable)
                {
                    const string warning = "Integration queue unavailable. Inspect database access. Restart to pause interrupted installations.";
                    if (log == null) logger.LogWarning(warning);
                    else log.Write(LogLevel.Error, "Integrations", warning + " " + OperationLog.Reason(ex));
                    unavailable = true;
                }
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private record Pending(int JobId, string App, string Version, string Settings);

    internal async Task RunOne(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var request = await db.Database.SqlQueryRaw<Pending>("""
            SELECT JobId,App,Version,Settings FROM Integrations WHERE Status='Queued' ORDER BY Changed LIMIT 1
            """).SingleOrDefaultAsync(ct);
        if (request == null) return;
        var id = request.JobId;
        var app = request.App;
        if (await db.Database.ExecuteSqlAsync($"""
            UPDATE Integrations SET Status='Running', Message='Checking cluster and release', Changed={Now}
            WHERE JobId={id} AND App={app} AND Status='Queued'
            """, ct) != 1) return;
        string status = "Paused", message = Interrupted;
        var area = app is "argo" or "argo-sync" or "flux" or "flux-sync" ? "GitOps" : "Integrations";
        var label = AddOn.Catalog.FirstOrDefault(a => a.Id == app)?.Label ?? "Unknown integration";
        var reference = log?.Write(LogLevel.Information, area, $"Job {id} · Checking {label} installation.");
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromMinutes(12));
            var token = limit.Token;
            var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == id, token);
            var selected = AddOn.Get(app);
            if (selected.Version != request.Version) throw new SafeError("Pinned version changed. Review and confirm again.");
            var settings = JsonSerializer.Deserialize<IntegrationOptions>(vault.Open($"integration-{id}-{app}", request.Settings))!;
            settings.Validate(selected, job);
            var dir = Path.Combine(scratch.Root, $"talos-job-integration-{Guid.NewGuid():N}");
            Directory.CreateDirectory(dir);
            try
            {
                await File.WriteAllTextAsync(Path.Combine(dir, "kubeconfig"), vault.Open($"kubeconfig-{id}", job.Kubeconfig!), token);
                using var client = http.CreateClient(IntegrationAssets.Client);
                var installer = new IntegrationInstaller(tools, dir, selected, token, artifacts);
                log?.Write(LogLevel.Debug, area, $"Job {id} · Starting {label} installation and rollout checks.", reference);
                await installer.Install(job, settings, client);
            }
            finally { Directory.Delete(dir, true); }
            status = "Installed";
            message = app switch
            {
                "storage" => $"Verified {job.Name}-vsphere. Reference it explicitly in claims. No test disk was created.",
                "listener" => $"Gateway {job.Name}-envoy reported the reserved VIP and a programmed HTTPS listener. Verify DNS, routing and TLS separately.",
                "argo-sync" => "Argo CD confirmed Synced. Verify workload health and future revisions in Argo CD.",
                "falcon" => "Falcon Operator rolled out and five definitions were established. Sensor deployment is separate.",
                "flux-sync" => "Flux confirmed the source and Kustomization were ready. Check future revisions in Flux.",
                _ => "Installation and rollout checks passed. Verify service functionality separately."
            };
        }
        catch (Exception error)
        {
            if (error is ReleaseDownloadError) message = error.Message;
            else if (error is SafeError) message = error.Message + " Inspect the release and any remaining resources before retrying.";
            if (log != null)
            {
                var advice = error switch
                {
                    ReleaseDownloadError => error.Message,
                    SafeError { Message: "The Kubernetes API is unavailable." } => "Check Kubernetes API access and credentials.",
                    SafeError when area == "GitOps" => "Review the controller, repository access and reconciliation status.",
                    SafeError => "Inspect the release and remaining resources before retrying.",
                    _ => OperationLog.Reason(error)
                };
                log.Write(LogLevel.Warning, area, $"Job {id} · {label} installation unconfirmed. {advice}", reference);
                message += $" Reference {reference}.";
            }
        }
        var saved = await db.Database.ExecuteSqlAsync($"""
            UPDATE Integrations SET Status={status}, Message={message}, Settings=NULL, Changed={Now}
            WHERE JobId={id} AND App={app} AND Status='Running'
            """, CancellationToken.None);
        if (saved == 1 && status == "Installed")
            log?.Write(LogLevel.Information, area, $"Job {id} · {label} installation verified.", reference);
    }
}
