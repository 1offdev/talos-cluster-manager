namespace Manager;

internal record ImageCheck(DateTime Checked, string? Tag);

// The quick-install pin advances only after the public image checks pass.
internal sealed class ManagerUpdates(IHttpClientFactory factory, string root, string? installed) : BackgroundService
{
    private readonly string setting = Path.Combine(root, "check-manager-image");
    private readonly SemaphoreSlim gate = new(1);
    private volatile ImageCheck? latest;
    private volatile bool enabled = File.Exists(Path.Combine(root, "check-manager-image"));
    internal bool Enabled => enabled;
    internal ImageCheck? Latest => latest;
    internal const string Repository = "ghcr.io/1offdev/talos-cluster-manager";
    internal string? Available => latest?.Tag is string tag &&
        ReleaseSource.Compare(installed, tag[1..]) == "Newer release" ? tag : null;

    internal async Task Configure(bool value, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (value) await File.WriteAllTextAsync(setting, "enabled", ct);
            else File.Delete(setting);
            enabled = value;
            if (!value) latest = null;
        }
        finally { gate.Release(); }
        if (value) await Refresh(ct);
    }

    internal async Task Refresh(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (!enabled || latest is { } last && last.Checked.AddDays(1) > DateTime.UtcNow) return;
            using var client = factory.CreateClient("ReleaseMetadata");
            client.MaxResponseContentBufferSize = 65536;
            var source = $"https://raw.githubusercontent.com/{ReleaseSource.Manager.Project}/main/.env.example";
            var text = await client.GetStringAsync(source, ct);
            var prefix = $"TALOS_MANAGER_IMAGE={Repository}:";
            var pin = text.Split('\n', StringSplitOptions.TrimEntries).SingleOrDefault(line => line.StartsWith(prefix, StringComparison.Ordinal));
            var tag = pin?[prefix.Length..];
            latest = new(DateTime.UtcNow, tag is { Length: < 64 } && tag.StartsWith('v') &&
                ReleaseSource.ValidVersion(tag[1..]) ? tag : null);
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            latest = new(DateTime.UtcNow, null);
        }
        finally { gate.Release(); }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(15));
        do
        {
            if (enabled) await Refresh(stoppingToken);
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}

public partial class ConsoleService
{
    internal async Task SetManagerChecks(ManagerUpdates updates, bool enabled, CancellationToken ct)
    {
        await using var db = await Authorized();
        await updates.Configure(enabled, ct);
        await Audit.Write(db, "admin", "Settings", enabled ? "Enabled daily manager image checks" : "Disabled daily manager image checks");
    }
}
