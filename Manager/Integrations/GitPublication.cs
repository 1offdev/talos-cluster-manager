using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace Manager;

internal record PullRequestTarget(string Repository, string Branch, string Token)
{
    public override string ToString() => "GitHub credentials excluded";

    internal Uri Api()
    {
        if (!Uri.TryCreate(Repository, UriKind.Absolute, out var url) || url.Scheme != "https" ||
            url.HostNameType != UriHostNameType.Dns || !url.IsDefaultPort || url.IsLoopback ||
            Repository != $"https://{url.Host}{url.AbsolutePath}" ||
            !Regex.IsMatch(url.AbsolutePath, @"\A/[A-Za-z0-9_-]{1,100}/[A-Za-z0-9_-][A-Za-z0-9._-]{0,99}\.git\z") ||
            !Regex.IsMatch(Branch, @"\A[A-Za-z0-9][A-Za-z0-9._/-]{0,119}\z") ||
            Branch.Contains("..") || Branch.Contains("//") || Branch.EndsWith('/') || Branch.EndsWith('.') ||
            Token.Length is < 1 or > 2048 || Token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))
            throw new SafeError("Check the HTTPS GitHub clone URL ending in .git, base branch and repository token.");
        var host = url.Host == "github.com" ? "api.github.com" : url.Host + "/api/v3";
        return new Uri($"https://{host}/repos{url.AbsolutePath[..^4]}/");
    }
}

internal record Publication(ExportPlan Plan, string Digest, PullRequestTarget Target, string Head)
{
    public override string ToString() => "Reviewed integration publication";

    internal async Task<string> Open(HttpClient client, GitFile file, CancellationToken ct)
    {
        if (file.Digest != Digest) throw new SafeError("The manifest changed. Start a new review.");
        var api = Target.Api();
        async Task<JsonElement> Request(HttpMethod method, string route, object? data = null)
        {
            using var request = new HttpRequestMessage(method, new Uri(api, route));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Target.Token);
            if (data != null) request.Content = JsonContent.Create(data);
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
                throw new SafeError($"GitHub HTTP {(int)response.StatusCode}. Check repository access, branch protection and whether the file or branch already exists.");
            await response.Content.LoadIntoBufferAsync(2 << 20, ct);
            using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));
            return json.RootElement.Clone();
        }

        var commit = await Request(HttpMethod.Get, "git/ref/heads/" + Target.Branch);
        var sha = commit.GetProperty("object").GetProperty("sha").GetString();
        if (!Regex.IsMatch(sha ?? "", @"\A[0-9a-f]{40}\z")) throw new SafeError("GitHub did not return a base revision.");
        var title = $"Add {AddOn.Get(Plan.App).Label} via {AddOn.Get(Plan.Controller).Label}";
        await Request(HttpMethod.Post, "git/refs", new { @ref = "refs/heads/" + Head, sha });
        // No sha in this PUT. GitHub rejects changes to a file already present at this path.
        await Request(HttpMethod.Put, "contents/" + file.Path, new
        {
            message = title, branch = Head, content = Convert.ToBase64String(Encoding.UTF8.GetBytes(file.Body))
        });
        var pr = await Request(HttpMethod.Post, "pulls", new
        {
            title, head = Head, @base = Target.Branch, draft = true,
            body = "Review ownership, prerequisites, permissions, namespace isolation and any cluster-specific values before merging. A merge may trigger automatic reconciliation.\n\nManifest SHA-256: " + Digest
        });
        var number = pr.GetProperty("number").GetInt32();
        if (number <= 0) throw new SafeError("Cannot confirm the pull request.");
        return Target.Repository[..^4] + "/pull/" + number;
    }
}

public record PublicationStatus(int JobId, string App, string State, string Head, string Message, string? Link);

internal sealed class PublicationWorker(IDbContextFactory<Store> factory, Vault vault, ArtifactStore artifacts,
    IHttpClientFactory http, ITools tools, Scratch scratch, ILogger<PublicationWorker> logger) : BackgroundService
{
    internal static async Task Initialize(Store db)
    {
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS GitPublications(
              JobId INTEGER NOT NULL, App TEXT NOT NULL, State TEXT NOT NULL, Head TEXT NOT NULL,
              Message TEXT NOT NULL, Link TEXT, Payload TEXT, PRIMARY KEY(JobId,App));
            """);
    }

    internal static Task Pause(Store db, bool restore) => db.Database.ExecuteSqlAsync($"""
        UPDATE GitPublications SET State='Paused',Payload=NULL,Message='Interrupted. Check the branch and pull requests in GitHub before starting another review.'
        WHERE State='Running' OR (State='Queued' AND {restore})
        """);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await using (var db = await factory.CreateDbContextAsync(stoppingToken)) await Pause(db, false);
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(4));
        do
        {
            try { await RunOne(stoppingToken); }
            catch (Exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Git publication queue unavailable. Review the database and pending branches.");
            }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    private record Pending(int JobId, string App, string Head, string Payload);
    internal async Task RunOne(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var item = await db.Database.SqlQueryRaw<Pending>(
            "SELECT JobId,App,Head,Payload FROM GitPublications WHERE State='Queued' ORDER BY rowid LIMIT 1").SingleOrDefaultAsync(ct);
        if (item == null) return;
        if (await db.Database.ExecuteSqlAsync($"""
            UPDATE GitPublications SET State='Running', Message='Preparing draft pull request'
            WHERE JobId={item.JobId} AND App={item.App} AND Head={item.Head} AND State='Queued'
            """, ct) != 1) return;
        string? link = null;
        var message = "Outcome unknown. Check the branch and pull requests before resubmitting.";
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromMinutes(3));
            var token = limit.Token;
            var publication = JsonSerializer.Deserialize<Publication>(vault.Open($"pr-{item.JobId}-{item.Head}", item.Payload))!;
            var job = await db.Jobs.AsNoTracking().SingleAsync(x => x.Id == item.JobId, token);
            var file = await GitExport.Build(job, publication.Plan, async (id, cancel) =>
                await File.ReadAllBytesAsync(await artifacts.Fetch(id, cancel), cancel), token);
            await PublicationPreflight.Inspect(db, job, publication.Plan, vault, scratch, tools, token);
            using var client = http.CreateClient(IntegrationAssets.Client);
            link = await publication.Open(client, file, token);
            message = "Draft created. Review and merge in GitHub, then verify reconciliation.";
        }
        catch (SafeError error) { message = error.Message + " Inspect the branch before retrying."; }
        catch (HttpRequestException) { message = "GitHub connection failed. Check HTTPS trust and inspect the branch before retrying."; }
        catch (Exception) { /* No automatic replay after a possibly successful write. */ }
        var state = link == null ? "Paused" : "Submitted";
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlAsync($"""
            UPDATE GitPublications SET State={state},Payload=NULL,Message={message},Link={link}
            WHERE JobId={item.JobId} AND App={item.App} AND Head={item.Head}
            """);
        await Audit.Write(db, "system:gitops", "Integration", $"{item.App} draft pull request · {state}", item.JobId);
        await tx.CommitAsync();
    }
}

public partial class ConsoleService
{
    internal async Task<GitFile> PreviewExport(int id, ExportPlan plan, ArtifactStore artifacts, CancellationToken ct)
    {
        await using var db = await Authorized();
        var job = await db.Jobs.AsNoTracking().SingleAsync(x => x.Id == id, ct);
        var file = await GitExport.Build(job, plan, async (key, cancel) =>
            await File.ReadAllBytesAsync(await artifacts.Fetch(key, cancel), cancel), ct);
        await Audit.Write(db, "admin", "Integration", $"Prepared {plan.App} for {plan.Controller} export", id);
        return file;
    }

    internal async Task<PublicationStatus[]> Publications(int id)
    {
        await using var db = await Authorized();
        return await db.Database.SqlQuery<PublicationStatus>($"""
            SELECT JobId,App,State,Head,Message,Link FROM GitPublications WHERE JobId={id} ORDER BY rowid DESC
            """).ToArrayAsync();
    }

    internal async Task SubmitExport(int id, ExportPlan plan, string digest, PullRequestTarget target, string confirmation, string? previous)
    {
        await using var db = await Authorized();
        await using var tx = await db.Database.BeginTransactionAsync();
        var job = await db.Jobs.AsNoTracking().SingleAsync(x => x.Id == id);
        GitExport.Validate(job, plan);
        target.Api();
        if (confirmation != job.Name) throw new SafeError("Type the cluster name to confirm.");
        await IntegrationWorker.RequireIdle(db, id);
        var head = $"tcm/{plan.App}-{Guid.NewGuid():N}";
        var request = new Publication(plan, digest, target, head);
        var payload = vault.Seal($"pr-{id}-{head}", JsonSerializer.Serialize(request));
        if (await db.Database.ExecuteSqlAsync($"""
            INSERT INTO GitPublications(JobId,App,State,Head,Payload,Message)
            VALUES({id},{plan.App},'Queued',{head},{payload},'Waiting to create a draft pull request')
            ON CONFLICT(JobId,App) DO UPDATE SET State='Queued',Head=excluded.Head,Payload=excluded.Payload,
              Message=excluded.Message,Link=NULL WHERE GitPublications.State IN ('Paused','Submitted') AND GitPublications.Head={previous}
            """) != 1) throw new SafeError("Another submission exists. Review the latest branch first.");
        await Approve(db, job, $"Create draft pull request for {plan.App} via {plan.Controller}");
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }
}
