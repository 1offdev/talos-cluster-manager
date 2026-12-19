using System.Collections.Concurrent;
using System.Text.Json;

namespace Manager;

internal sealed record SourceSettings(string Mirror, bool MirrorOnly, bool Weekly, ArtifactBucket? S3)
{
    public int LimitMiB { get; init; } = 4096;
    public Guid Revision { get; init; } = Guid.NewGuid();
}

internal record ArtifactRow(Artifact Item, long LocalBytes, long? RemoteBytes, string S3,
    string Health, DateTime? Checked, string Issue)
{
    internal bool Cached => LocalBytes > 0;
}

internal sealed partial class ArtifactStore : BackgroundService
{
    internal const long ReserveBytes = 1L << 30;
    private readonly string cache, config, journal;
    private readonly Vault vault;
    private readonly OperationLog log;
    private readonly Artifact[] items;
    private readonly Func<long> available;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly SemaphoreSlim signal = new(0, 1);
    private readonly ConcurrentDictionary<string, (DateTime Time, string Issue)> checks = new();
    private volatile Dictionary<string, long>? remote;
    private volatile SourceSettings settings = new("", false, false, null);
    private volatile string status = "";
    private volatile bool checking;
    private bool unreadable;
    private int imageUsers;

    internal ArtifactStore(string root, string cache, Vault vault, OperationLog log, Artifact[]? items = null, Func<long>? free = null)
    {
        this.cache = cache;
        this.vault = vault;
        this.log = log;
        this.items = items ?? ArtifactCatalog.Items;
        available = free ?? (() => new DriveInfo(cache).AvailableFreeSpace);
        config = Path.Combine(root, "software.protected");
        journal = Path.Combine(root, "software-migration");
        try
        {
            if (File.Exists(config))
                settings = JsonSerializer.Deserialize<SourceSettings>(vault.Open("software", File.ReadAllText(config))) ?? throw new JsonException();
            if (File.Exists(journal)) status = "Transfer interrupted. Preview again to continue with remaining files.";
        }
        catch (Exception)
        {
            unreadable = true;
            status = "Cannot read software settings. Restore the original protection keys or save new settings.";
        }
    }

    internal SourceSettings Settings => settings;
    internal string Status => status;
    internal bool Checking => checking;
    internal long FreeBytes
    {
        get
        {
            try { Directory.CreateDirectory(cache); return available(); }
            catch (Exception) { return -1; }
        }
    }
    internal long UsedBytes
    {
        get
        {
            try
            {
                if (!Directory.Exists(cache)) return 0;
                var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false,
                    AttributesToSkip = FileAttributes.ReparsePoint };
                return new DirectoryInfo(cache).EnumerateFiles("*", options).Sum(f => f.Length);
            }
            catch (Exception) { return -1; }
        }
    }

    private string Local(Artifact item, string digest) =>
        Path.Combine(cache, digest + (item.Image == null ? ".artifact" : ".ova"));

    internal ArtifactRow[] Rows()
    {
        var sizes = remote;
        return items.Select(item =>
        {
            long bytes = 0;
            foreach (var digest in item.Digests)
            {
                var file = new FileInfo(Local(item, digest));
                if (file.Exists && file.LinkTarget == null) bytes += file.Length;
            }
            long? total = sizes == null ? null : item.Digests.Sum(d => sizes.GetValueOrDefault(d));
            var tested = checks.TryGetValue(item.Id, out var check);
            return new ArtifactRow(item, bytes, total, settings.S3 == null ? "Off" : total switch
            {
                null => "Unknown", 0 => "Missing", _ => "Present"
            }, !tested ? "Unchecked" : check.Issue == "" ? "Reachable" : "Issue",
                tested ? check.Time : null, check.Issue ?? "");
        }).ToArray();
    }

    private ArtifactBucket Resolve(ArtifactBucket value)
    {
        if (value.Access == "" && value.Secret == "" && settings.S3 is { } old)
        {
            value = (value with { Access = old.Access, Secret = old.Secret }).Validate();
            if (value != old) throw new SafeError("Re-enter both keys for a changed S3 destination or trust setting.");
        }
        return value.Validate();
    }

    internal Task Test(ArtifactBucket bucket, CancellationToken ct) => Resolve(bucket).Test(ct);

    internal async Task Save(SourceSettings next, CancellationToken ct)
    {
        if (next.LimitMiB is < 256 or > 32768) throw new SafeError("Set the cache limit between 256 and 32768 MiB.");
        var mirror = next.Mirror.Trim().TrimEnd('/');
        if ((mirror != "" || next.MirrorOnly) && (!Uri.TryCreate(mirror, UriKind.Absolute, out var uri) ||
            uri is not { Scheme: "https", UserInfo: "", Query: "", Fragment: "" } || uri.IsLoopback))
            throw new SafeError("Enter an HTTPS mirror root without credentials, query or fragment.");
        Enter();
        try
        {
            var bucket = next.S3 == null ? null : Resolve(next.S3);
            if (bucket != null && bucket != settings.S3) await bucket.Test(ct);
            next = next with { S3 = bucket, Mirror = mirror, Revision = Guid.NewGuid() };
            await File.WriteAllTextAsync(config + ".tmp", vault.Seal("software", JsonSerializer.Serialize(next)), ct);
            File.Move(config + ".tmp", config, true);
            settings = next;
            unreadable = false;
            checks.Clear();
            remote = null;
            status = "";
            log.Write(LogLevel.Information, "Manager", "Administrator updated software source settings.");
        }
        finally { gate.Release(); }
    }

    private void Enter()
    {
        if (!gate.Wait(0)) throw new SafeError("Artifact cache busy. Wait for the current operation to finish.");
    }

    private void RequireReadable()
    {
        if (unreadable) throw new SafeError(status);
    }

    private static string Failure(Exception ex) => ex switch
    {
        SafeError safe => safe.Message,
        HttpRequestException http => $"HTTP transport failure ({http.HttpRequestError}). Check network and TLS trust.",
        OperationCanceledException => "Transfer timed out or was interrupted.",
        _ => "Check cache permissions, disk space and source availability."
    };

    internal void Check() => Queue(null);
    internal void Migrate(MigrationPlan plan) => Queue(plan);
    private MigrationPlan? pending;
    private void Queue(MigrationPlan? plan)
    {
        Enter();
        try
        {
            RequireReadable();
            if (plan != null)
            {
                if (plan.Revision != settings.Revision || !plan.Fits || plan.Count == 0)
                    throw new SafeError("Preview the transfer again.");
                File.WriteAllText(journal, DateTime.UtcNow.ToString("O"));
            }
            checking = true;
            status = "Queued";
            pending = plan;
            signal.Release();
        }
        catch { gate.Release(); throw; }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var next = DateTime.UtcNow;
        while (!stoppingToken.IsCancellationRequested)
        {
            if (!await signal.WaitAsync(TimeSpan.FromMinutes(1), stoppingToken))
            {
                if (!settings.Weekly || DateTime.UtcNow < next || !gate.Wait(0)) continue;
                checking = true;
                pending = null;
            }
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
                limit.CancelAfter(TimeSpan.FromHours(1));
                if (pending != null)
                {
                    await Transfer(pending, limit.Token);
                    File.Delete(journal);
                    log.Write(LogLevel.Information, "Manager", status);
                }
                else
                {
                    next = DateTime.UtcNow.AddDays(7);
                    await Probe(limit.Token);
                }
            }
            catch (Exception ex)
            {
                status = (pending == null ? "Check stopped. " : "Transfer stopped. Preview again to resume. ") + Failure(ex);
                log.Write(LogLevel.Warning, "Manager", status);
            }
            finally { pending = null; checking = false; gate.Release(); }
        }
    }

    private async Task Probe(CancellationToken ct)
    {
        var done = 0;
        await Parallel.ForEachAsync(items, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = ct },
            async (item, token) =>
            {
                var issue = "";
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                    timeout.CancelAfter(TimeSpan.FromSeconds(20));
                    var mirror = settings.Mirror != "";
                    await ArtifactDownloads.Transfer(item, new Uri(mirror ? $"{settings.Mirror}/{item.Digest}" : item.Url),
                        null, mirror, timeout.Token);
                }
                catch (Exception e) when (!token.IsCancellationRequested) { issue = Failure(e); }
                checks[item.Id] = (DateTime.UtcNow, issue);
                status = $"Checking sources · {Interlocked.Increment(ref done)} of {items.Length}";
            });
        status = $"Checked {done} sources · {checks.Values.Count(x => x.Issue != "")} issues";
    }
}
