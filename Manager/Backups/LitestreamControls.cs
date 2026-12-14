using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Manager;

internal sealed partial class BackupWorker
{
    private readonly SemaphoreSlim exclusive = new(1);
    private readonly SemaphoreSlim operations = new(1);
    internal record Snapshot(DateTime Timestamp, long Size, string Transaction);

    private static string Database(Store db) => Path.GetFullPath(db.Database.GetDbConnection().DataSource);
    private static string Socket(Store db) => Path.Combine(Path.GetDirectoryName(Database(db))!, "litestream.sock");

    internal async Task Sync(Store db, CancellationToken ct)
    {
        var result = await Tools.Execute(Toolchain.Current.Resolve("litestream"), "litestream",
            ["sync", "-socket", Socket(db), "-wait", "-timeout", "90", Database(db)], ct, seconds: 100);
        if (result.Code != 0) throw new SafeError("Sync not confirmed. Check the daemon, S3 access and destination settings.");
    }

    internal async Task<string> Diagnostics(Store db, CancellationToken ct)
    {
        var result = await Tools.Execute(Toolchain.Current.Resolve("litestream"), "litestream",
            ["list", "-socket", Socket(db), "-json"], ct, seconds: 15);
        if (result.Code != 0) return "Control socket unavailable";
        using var json = JsonDocument.Parse(result.Output);
        var row = json.RootElement.GetProperty("databases").EnumerateArray().Single(r => r.GetProperty("path").GetString() == Database(db));
        var last = row.TryGetProperty("last_sync_at", out var stamp) && stamp.TryGetDateTime(out var t) ? t.ToString("u") : "unavailable";
        var wal = new FileInfo(Database(db) + "-wal");
        return $"Last daemon sync {last} · SQLite WAL {(wal.Exists ? wal.Length : 0):N0} bytes";
    }

    internal async Task<Snapshot[]> History(Store db, CancellationToken ct)
    {
        var settings = await ManagerBackups.Read(db, vault, ct);
        var path = Database(db);
        var result = await Tools.Execute(Toolchain.Current.Resolve("litestream"), "litestream",
            ["ltx", "-config", "-", "-no-expand-env", "-level", "9", "-json", path], ct, seconds: 90, input: settings.Config(path));
        if (result.Code != 0) throw new SafeError("Snapshot listing failed. Review bucket access and the configured prefix.");
        using var json = JsonDocument.Parse(result.Output);
        if (json.RootElement.ValueKind == JsonValueKind.Null) return [];
        return json.RootElement.EnumerateArray().Select(r => new Snapshot(
            r.GetProperty("timestamp").GetDateTime(), r.GetProperty("size").GetInt64(), r.GetProperty("max_txid").GetString()!))
            .OrderByDescending(s => s.Timestamp).Take(100).ToArray();
    }

    internal enum Operation { Snapshot, Retention, Reset }

    internal async Task OneShot(Store db, int revision, Operation op, CancellationToken ct)
    {
        if (!await operations.WaitAsync(0, ct)) throw new SafeError("A backup operation is already running.");
        try
        {
            // Queue before waking the daemon so only one writer ever owns replication metadata.
            var acquired = exclusive.WaitAsync(ct);
            Reload();
            await acquired;
            try
            {
                var settings = await ManagerBackups.Read(db, vault, ct);
                if (settings.Revision != revision || settings.Stream == "") throw new SafeError("Reload the saved destination first.");
                var path = Database(db);
                string[] args = op switch
                {
                    Operation.Snapshot => ["replicate", "-once", "-force-snapshot"],
                    Operation.Retention when settings.Retention => ["replicate", "-once", "-enforce-retention"],
                    Operation.Reset when !settings.Enabled => ["reset"],
                    _ => throw new SafeError("Disable streaming before a local reset. Retention enforcement requires deletion to be enabled.")
                };
                Status = "Running Litestream " + op;
                var result = await Tools.Execute(Toolchain.Current.Resolve("litestream"), "litestream",
                    [.. args, "-no-expand-env", "-config", "-", .. op == Operation.Reset ? new[] { path } : Array.Empty<string>()],
                    ct, seconds: 600, input: settings.Config(path));
                if (result.Code != 0) throw new SafeError("Litestream could not confirm this operation. Check storage access and list snapshots before retrying.");
            }
            finally { exclusive.Release(); }
        }
        finally { operations.Release(); Reload(); }
    }
}
