using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.EntityFrameworkCore;

namespace Manager;

internal sealed class EtcdSnapshots(IDbContextFactory<Store> factory, Vault vault, Scratch scratch, ITools tools,
    OperationLog? log = null) : BackgroundService
{
    internal sealed record Copy(string Stream, int JobId, long Stamp, string ObjectKey, string Result);

    internal static AmazonS3Client Client(BackupSettings settings)
    {
        var options = new AmazonS3Config { ForcePathStyle = settings.PathStyle, MaxErrorRetry = 2 };
        if (settings.Ca != "") options.HttpClientFactory = new S3Transport(settings.Ca);
        if (settings.Endpoint == "") options.RegionEndpoint = RegionEndpoint.GetBySystemName(settings.Region);
        else
        {
            options.ServiceURL = settings.Endpoint;
            options.AuthenticationRegion = settings.Region;
        }
        return new AmazonS3Client(new BasicAWSCredentials(settings.Access, settings.Secret), options);
    }

    internal volatile string? CapturingCluster;
    private readonly SemaphoreSlim wake = new(0, 1);
    public void Wake()
    {
        try { wake.Release(); } catch (SemaphoreFullException) { }
    }

    public async Task Request(Store db, int revision, int id)
    {
        var settings = await ManagerBackups.Read(db, vault);
        if (settings.Revision != revision || settings.Stream == "" || !settings.Clusters.Contains(id))
            throw new SafeError("Save a backup schedule for this cluster first.");
        if (await db.Database.ExecuteSqlAsync($"INSERT OR IGNORE INTO EtcdRequests(Stream,JobId) VALUES({settings.Stream},{id})") != 1)
            throw new SafeError("A snapshot request is already pending.");
        Wake();
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await using var db = await factory.CreateDbContextAsync(stop);
                var settings = await ManagerBackups.Read(db, vault, stop);
                foreach (var id in settings.Clusters)
                {
                    using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    limit.CancelAfter(TimeSpan.FromMinutes(15));
                    if ((await ManagerBackups.Read(db, vault, stop)).Revision != settings.Revision) break;
                    try { await Capture(db, settings, id, limit.Token); }
                    catch (Exception ex) when (!stop.IsCancellationRequested)
                    {
                        log?.Write(LogLevel.Error, "Backups", $"Job {id} · etcd snapshot or retention failed. Check the Talos endpoint, disk space and bucket permissions. {OperationLog.Reason(ex)}");
                        await db.Database.ExecuteSqlAsync($"""
                            UPDATE EtcdCopies SET Result='Failed or interrupted. Check the Talos endpoint, disk space and bucket permissions.'
                            WHERE JobId={id} AND Stream={settings.Stream} AND Result='Running'
                            """, stop);
                    }
                }
            }
            catch (Exception ex) when (!stop.IsCancellationRequested)
            {
                log?.Write(LogLevel.Error, "Backups", $"Snapshot scheduler failed. Retrying in one minute. {OperationLog.Reason(ex)}");
            }
            await wake.WaitAsync(TimeSpan.FromMinutes(1), stop);
        }
    }

    internal static long? Revision(string output)
    {
        // Only retain the revision number from the pinned talosctl status line.
        var revision = System.Text.RegularExpressions.Regex.Match(output,
            @"(?m)^snapshot info: hash [0-9a-f]{8}, revision ([0-9]{1,19}), total keys ");
        return revision.Success && long.TryParse(revision.Groups[1].Value, out var value) && value > 0 ? value : null;
    }

    internal async Task Capture(Store db, BackupSettings settings, int id, CancellationToken ct)
    {
        var job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == id && j.Status == "Complete", ct);
        if (job?.Talosconfig == null || job.Plan.Imported) return;
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var last = await db.Database.SqlQuery<Copy>($"SELECT * FROM EtcdCopies WHERE Stream={settings.Stream} AND JobId={id}")
            .OrderByDescending(c => c.Stamp).FirstOrDefaultAsync(ct);
        var requested = await db.Database.ExecuteSqlAsync($"DELETE FROM EtcdRequests WHERE Stream={settings.Stream} AND JobId={id}", ct);
        if (requested == 0 && last != null && now - last.Stamp < (last.Result == "Verified" ? settings.EtcdHours * 3600 : 900)) return;
        log?.Write(LogLevel.Debug, "Backups", $"Job {id} · Starting etcd snapshot.");
        var key = $"{settings.Root}/etcd/{id}/{now}-{Guid.NewGuid():N}.snapshot";
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO EtcdCopies(Stream,JobId,Stamp,ObjectKey,Result) VALUES({settings.Stream},{id},{now},{key},'Running')
            """, ct);
        var dir = Directory.CreateDirectory(Path.Combine(scratch.Root, "talos-job-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            CapturingCluster = job.Name;
            await File.WriteAllTextAsync(Path.Combine(dir, "talosconfig"), vault.Open("talosconfig-" + id, job.Talosconfig), ct);
            var node = job.Nodes.First(n => n.Control && !n.Removed && n.Ip != null).Ip!;
            var file = Path.Combine(dir, "etcd.snapshot");
            var result = await tools.Run("talosctl", ["etcd", "snapshot", file, "--talosconfig", "talosconfig", "-e", node, "-n", node],
                ct, cwd: dir, seconds: 300);
            if (result.Code != 0 || new FileInfo(file).Length == 0) throw new SafeError("No snapshot.");
            using var client = Client(settings);
            await using var data = File.OpenRead(file);
            var bytes = data.Length;
            var hash = Convert.FromHexString(await EtcdRecovery.Checksum(data, bytes, null, ct));
            data.Position = 0;
            var upload = new PutObjectRequest { BucketName = settings.Bucket, Key = key, InputStream = data };
            if (settings.KmsKey.Length > 0)
            {
                upload.ServerSideEncryptionMethod = ServerSideEncryptionMethod.AWSKMS;
                upload.ServerSideEncryptionKeyManagementServiceKeyId = settings.KmsKey;
            }
            if (settings.StorageClass.Length > 0) upload.StorageClass = S3StorageClass.FindValue(settings.StorageClass);
            await client.PutObjectAsync(upload, ct);
            using var restored = await client.GetObjectAsync(settings.Bucket, key, ct);
            var downloaded = Convert.FromHexString(await EtcdRecovery.Checksum(restored.ResponseStream, bytes, null, ct));
            if (!hash.SequenceEqual(downloaded)) throw new SafeError("Snapshot checksum mismatch.");
            await EtcdRecovery.Record(db, settings, job, key, bytes, hash, ct, Revision(result.Output));
            log?.Write(LogLevel.Information, "Backups", $"Job {id} · etcd snapshot uploaded and checksum verified.");
            // Only retire this installation's recorded copies following a verified replacement.
            if (!settings.Retention || (await ManagerBackups.Read(db, vault, ct)).Revision != settings.Revision) return;
            var cutoff = now - settings.KeepDays * 86400L;
            var expired = await db.Database.SqlQuery<Copy>($"""
                SELECT * FROM EtcdCopies WHERE Stream={settings.Stream} AND JobId={id} AND Stamp<{cutoff} AND Result='Verified'
                """).Take(50).ToArrayAsync(ct);
            foreach (var copy in expired)
            {
                if (!copy.ObjectKey.StartsWith($"{settings.Root}/etcd/{id}/", StringComparison.Ordinal)) continue;
                await client.DeleteObjectAsync(settings.Bucket, copy.ObjectKey, ct);
                await db.Database.ExecuteSqlAsync($"DELETE FROM EtcdCopies WHERE ObjectKey={copy.ObjectKey}", ct);
            }
        }
        finally
        {
            CapturingCluster = null;
            Directory.Delete(dir, true);
        }
    }
}
