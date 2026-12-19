using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components;

namespace Manager.Components;

public partial class SourcePanel : IAsyncDisposable
{
    [Inject] private ArtifactStore Sources { get; set; } = null!;
    [Inject] private Sessions Sessions { get; set; } = null!;
    [CascadingParameter] private Task<AuthenticationState> Authentication { get; set; } = null!;

    private enum View { Catalog, Settings, Migration, Artifact }
    private View view;
    private ElementReference heading;
    private bool focus, busy, checking, expired, clearing, issuesOnly, confirmed;
    private string filter = "", kind = "", status = "", error = "", notice = "";
    private string? selected;
    private ArtifactRow[] rows = [];
    private SourceSettings settings = new("", false, false, null);
    private long used, free;
    private MigrationPlan? plan;
    private bool toS3;
    private readonly CancellationTokenSource lifetime = new();
    private Task? monitor;
    private bool Locked => busy || checking;

    private string mirror = "", bucket = "", region = "", endpoint = "", prefix = "", access = "", secret = "", ca = "";
    private bool mirrorOnly, weekly, enableBucket, pathStyle;
    private int limit;
    private Guid editRevision;
    private ArtifactBucket Bucket => new(bucket, region, endpoint, prefix, access, secret, pathStyle) { Ca = ca };

    private IEnumerable<ArtifactRow> Visible => rows.Where(r =>
        (!issuesOnly || HasIssue(r)) &&
        (kind == "" || r.Item.Category == kind) &&
        $"{r.Item.Label} {r.Item.Version} {r.Item.FileName}".Contains(filter.Trim(), StringComparison.OrdinalIgnoreCase));

    private static string Size(long? bytes) => bytes switch
    {
        null or < 0 => "Unknown",
        >= 1L << 30 => $"{bytes / 1073741824d:0.##} GiB",
        >= 1L << 20 => $"{bytes / 1048576d:0.##} MiB",
        >= 1024 => $"{bytes / 1024d:0.##} KiB",
        _ => $"{bytes} B"
    };

    private async Task<bool> Authorized()
    {
        expired = !Sessions.Valid((await Authentication).User);
        if (expired) ClearKeys();
        return !expired;
    }

    protected override async Task OnInitializedAsync()
    {
        if (await Authorized()) Refresh();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender) monitor = Poll(lifetime.Token);
        if (focus && !expired)
        {
            focus = false;
            await heading.FocusAsync();
        }
    }

    private async Task Poll(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
        while (await timer.WaitForNextTickAsync(token))
        {
            if (!await Authorized())
            {
                StateHasChanged();
                return;
            }
            Refresh();
            StateHasChanged();
        }
    }

    private void Refresh()
    {
        var latest = Sources.Settings;
        settings = latest.S3 == null ? latest : latest with { S3 = latest.S3 with { Access = "", Secret = "" } };
        if (plan != null && plan.Revision != settings.Revision)
        {
            plan = null;
            confirmed = false;
            error = "Settings changed. Preview the transfer again.";
        }
        status = Sources.Status;
        checking = Sources.Checking;
        rows = Sources.Rows();
        used = Sources.UsedBytes;
        free = Sources.FreeBytes;
    }

    private void Open(View target, string? item = null)
    {
        view = target;
        focus = true;
        selected = item;
        plan = null;
        confirmed = clearing = false;
        notice = error = "";
        ClearKeys();
        if (target != View.Settings) return;
        editRevision = settings.Revision;
        mirror = settings.Mirror;
        mirrorOnly = settings.MirrorOnly;
        weekly = settings.Weekly;
        limit = settings.LimitMiB;
        enableBucket = settings.S3 != null;
        var saved = settings.S3 ?? new();
        bucket = saved.Bucket;
        region = saved.Region;
        endpoint = saved.Endpoint;
        prefix = saved.Prefix;
        ca = saved.Ca;
        pathStyle = saved.PathStyle;
    }

    private void ClearKeys() => access = secret = "";

    private async Task Run(Func<CancellationToken, Task> action, string success = "")
    {
        if (busy) return;
        busy = true;
        notice = error = "";
        try
        {
            if (!await Authorized()) return;
            await action(lifetime.Token);
            notice = success;
        }
        catch (SafeError ex) { error = ex.Message; }
        catch (OperationCanceledException) { error = "Operation interrupted. Check the cache before retrying."; }
        catch (Exception) { error = "Operation failed. Review the manager logs and verify storage access."; }
        finally
        {
            busy = false;
            if (!expired && !lifetime.IsCancellationRequested) Refresh();
        }
    }

    private Task Check() => Run(_ => { Sources.Check(); return Task.CompletedTask; });
    private Task Save() => Run(async ct =>
    {
        if (editRevision != Sources.Settings.Revision) throw new SafeError("Settings changed. Reopen source settings and review the new values.");
        await Sources.Save(new(mirror, mirrorOnly, weekly, enableBucket ? Bucket : null) { LimitMiB = limit }, ct);
        Open(View.Catalog);
    }, "Software sources saved.");

    private Task Preview(bool destinationS3) => Run(async ct =>
    {
        plan = null;
        confirmed = false;
        toS3 = destinationS3;
        plan = await Sources.Preview(toS3, ct);
    });

    private Task StartMigration() => Run(_ =>
    {
        if (confirmed && plan is { Fits: true, Count: > 0 })
        {
            Sources.Migrate(plan);
            Open(View.Catalog);
        }
        return Task.CompletedTask;
    });

    public async ValueTask DisposeAsync()
    {
        lifetime.Cancel();
        try { if (monitor != null) await monitor; }
        catch (OperationCanceledException) { }
        lifetime.Dispose();
    }
}
