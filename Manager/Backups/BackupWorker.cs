using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Manager;

internal sealed partial class BackupWorker(IDbContextFactory<Store> factory, Vault vault, Scratch scratch, OperationLog? log = null) : BackgroundService
{
    internal volatile string Status = "Checking backup configuration";
    internal volatile string? LastCheck;
    internal bool Verifying => verify.CurrentCount == 0;
    internal bool Operating => operations.CurrentCount == 0;
    private readonly SemaphoreSlim verify = new(1);
    private readonly SemaphoreSlim changed = new(0, 1);
    internal void Reload()
    {
        LastCheck = null;
        if (changed.CurrentCount == 0)
            try { changed.Release(); } catch (SemaphoreFullException) { }
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await using var db = await factory.CreateDbContextAsync(stop);
                var settings = await ManagerBackups.Read(db, vault, stop);
                if (!settings.Enabled)
                {
                    if (Status != "Checking backup configuration" && Status != "Database streaming off")
                        log?.Write(LogLevel.Information, "Backups", "Database streaming disabled.");
                    Status = "Database streaming off";
                    await changed.WaitAsync(stop);
                    continue;
                }
                await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL", stop);
                var path = Path.GetFullPath(db.Database.GetDbConnection().DataSource);
                await exclusive.WaitAsync(stop);
                try
                {
                    if ((await ManagerBackups.Read(db, vault, stop)).Revision != settings.Revision) continue;
                    await Stream(settings, path, stop);
                }
                finally { exclusive.Release(); }
                if (Status == "Applying settings") continue;
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                const string warning = "Could not start replication. Check protection keys, tool verification and database access.";
                if (Status != warning) log?.Write(LogLevel.Error, "Backups", $"{warning} {OperationLog.Reason(ex)}");
                Status = warning;
            }
            await changed.WaitAsync(TimeSpan.FromSeconds(30), stop);
        }
    }

    private async Task Stream(BackupSettings settings, string database, CancellationToken stop)
    {
        var start = new ProcessStartInfo(Toolchain.Current.Resolve("litestream"))
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { "replicate", "-no-expand-env", "-config", "-", "-log-level", "warn" }
        };
        start.Environment.Clear();
        foreach (var name in new[] { "SSL_CERT_FILE", "SSL_CERT_DIR", "HTTPS_PROXY", "NO_PROXY", "https_proxy", "no_proxy" })
            if (Environment.GetEnvironmentVariable(name) is string value) start.Environment[name] = value;

        var control = Path.Combine(Path.GetDirectoryName(database)!, "litestream.sock");
        using var child = Process.Start(start) ?? throw new IOException();
        var reported = 0;
        async Task Drain(StreamReader reader)
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                if (!line.Contains("error", StringComparison.OrdinalIgnoreCase)) continue;
                // Litestream may include S3 URLs and credentials. Never copy its output, even for debug.
                const string warning = "Replication reported an error. Check S3 permissions, region and TLS, then verify a restore.";
                if (Interlocked.Exchange(ref reported, 1) == 0)
                    log?.Write(LogLevel.Error, "Backups", warning);
                Status = warning;
            }
        }
        Status = "Litestream running · restore unverified";
        var output = Drain(child.StandardOutput);
        var errors = Drain(child.StandardError);
        try
        {
            await child.StandardInput.WriteAsync(settings.Config(database, control).AsMemory(), stop);
            child.StandardInput.Close();
            log?.Write(LogLevel.Information, "Backups", "Litestream started. Verify a restore to confirm replication.");
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(stop);
            var exit = child.WaitForExitAsync(wait.Token);
            var apply = changed.WaitAsync(wait.Token);
            var done = await Task.WhenAny(exit, apply);
            await wait.CancelAsync();
            if (done == exit) await exit;
            else await apply;
            Status = done == exit ? "Litestream stopped. Retrying in 30 seconds." : "Applying settings";
            if (done == exit) log?.Write(LogLevel.Error, "Backups", "Litestream stopped unexpectedly. Retrying in 30 seconds.");
        }
        finally
        {
            if (!child.HasExited)
            {
                // SIGTERM lets Litestream flush pending WAL frames before exit.
                try
                {
                    using var signal = Process.Start(new ProcessStartInfo("/bin/kill") { UseShellExecute = false, ArgumentList = { "-TERM", child.Id.ToString() } });
                    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
                    await child.WaitForExitAsync(limit.Token);
                }
                catch (Exception) { if (!child.HasExited) child.Kill(true); }
            }
            await child.WaitForExitAsync();
            await Task.WhenAll(output, errors);
        }
    }

    internal async Task Verify(Store db, CancellationToken ct, DateTime? point = null)
    {
        if (!await verify.WaitAsync(0, ct)) throw new SafeError("A restore check is already running.");
        var dir = Path.Combine(scratch.Root, "talos-job-" + Guid.NewGuid().ToString("N"));
        try
        {
            var settings = await ManagerBackups.Read(db, vault, ct);
            if (settings.Stream == "" || !settings.Enabled && point == null) throw new SafeError("Enable streaming first.");
            if (point > DateTime.UtcNow) throw new SafeError("Choose a UTC time in the past.");
            await BackupHealth.Begin(db, settings, point.HasValue, ct);
            var marker = Guid.NewGuid().ToString("N");
            string[] when = [];
            if (point == null)
            {
                await db.Database.ExecuteSqlAsync($"UPDATE BackupSettings SET Probe={marker} WHERE Id=1", ct);
                LastCheck = "Waiting for the new verification marker";
                await Sync(db, ct);
            }
            else
            {
                when = ["-timestamp", point.Value.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture)];
                LastCheck = "Restoring selected time into temporary storage";
            }
            Directory.CreateDirectory(dir);
            var file = Path.Combine(dir, "check.db");
            var path = Path.GetFullPath(db.Database.GetDbConnection().DataSource);
            var result = await Tools.Execute(Toolchain.Current.Resolve("litestream"), "litestream",
                ["restore", "-no-expand-env", "-config", "-", .. when, "-o", file, path], ct, cwd: dir, seconds: 300, input: settings.Config(path));
            if (result.Code != 0) throw new SafeError("Restore failed. Check the S3 destination, permissions, TLS and replication status.");
            await using var copy = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = file, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
            await copy.OpenAsync(ct);
            using var cmd = copy.CreateCommand();
            cmd.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA integrity_check";
            if ((string?)await cmd.ExecuteScalarAsync(ct) != "ok") throw new SafeError("The restored database failed its integrity check.");
            cmd.CommandText = "SELECT Probe FROM BackupSettings WHERE Id=1";
            if (point == null && await cmd.ExecuteScalarAsync(ct) as string != marker) throw new SafeError("The restored copy lacks the latest marker. Check replication delay and retry.");
            if ((await ManagerBackups.Read(db, vault, ct)).Revision != settings.Revision) throw new SafeError("Destination changed. Repeat verification.");
            cmd.CommandText = "SELECT Protected FROM BackupSettings WHERE Id=1";
            var sealedSettings = (string)(await cmd.ExecuteScalarAsync(ct))!;
            if (System.Text.Json.JsonSerializer.Deserialize<BackupSettings>(vault.Open("backup-s3", sealedSettings))?.Stream != settings.Stream)
                throw new SafeError("The selected point does not belong to this backup stream.");
            await BackupHealth.Passed(db, settings, point, ct);
            LastCheck = point == null ? $"Restored, integrity checked and marker verified at {DateTime.UtcNow:u}"
                : $"Historical copy verified for {when[1]}. Live state unchanged.";
            if (Status.StartsWith("Litestream running")) Status = "Litestream running";
        }
        catch { LastCheck = "Restore verification did not complete successfully."; throw; }
        finally
        {
            verify.Release();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
    }
}
