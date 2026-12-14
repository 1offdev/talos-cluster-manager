using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Manager;

internal static class EtcdRecovery
{
    private static readonly SemaphoreSlim Transfers = new(2);
    internal sealed record Snapshot(string ObjectKey, int JobId, long Stamp, string ClusterName, string Vip,
        string TalosVersion, string KubernetesVersion, long Bytes, string Digest, string Stream);

    // Keep the destination identity without credentials. A database recovery
    // starts a fresh stream but can still retrieve its verified predecessor.
    internal static string Destination(BackupSettings settings) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',
            settings.Endpoint, settings.Region, settings.Bucket, settings.Prefix, settings.PathStyle.ToString()))));

    internal static async Task Record(Store db, BackupSettings settings, Job job, string key, long bytes, byte[] hash, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (await db.Database.ExecuteSqlAsync($"""
            UPDATE EtcdCopies SET Result='Verified'
            WHERE ObjectKey={key} AND JobId={job.Id} AND Stream={settings.Stream} AND Result='Running'
            """, ct) != 1) throw new SafeError("Snapshot record changed.");
        var plan = job.Plan;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO EtcdIntegrity(ObjectKey,Destination,ClusterName,Vip,TalosVersion,KubernetesVersion,Bytes,Digest)
            VALUES({key},{Destination(settings)},{plan.Name},{plan.Vip},{plan.TalosVersion},{plan.KubernetesVersion},
                   {bytes},{Convert.ToHexStringLower(hash)})
            """, ct);
        await tx.CommitAsync(ct);
    }

    internal static IQueryable<Snapshot> Verified(Store db, BackupSettings settings) =>
        db.Database.SqlQuery<Snapshot>($"""
            SELECT c.ObjectKey,c.JobId,c.Stamp,m.ClusterName,m.Vip,m.TalosVersion,m.KubernetesVersion,m.Bytes,m.Digest,c.Stream
            FROM EtcdCopies c JOIN EtcdIntegrity m ON c.ObjectKey=m.ObjectKey
            WHERE c.Result='Verified' AND m.Destination={Destination(settings)}
            """);

    internal static bool Matches(BackupSettings settings, Snapshot item)
    {
        var prefix = $"{settings.Prefix}/{item.Stream}/etcd/{item.JobId}/{item.Stamp}-";
        return item.Bytes is > 0 and <= 8L * 1024 * 1024 * 1024 && item.JobId > 0 && item.Stamp > 0 &&
            Guid.TryParseExact(item.Stream, "N", out _) &&
            item.ObjectKey.StartsWith(prefix, StringComparison.Ordinal) && item.ObjectKey.EndsWith(".snapshot", StringComparison.Ordinal) &&
            item.ObjectKey.Length == prefix.Length + 32 + ".snapshot".Length &&
            Guid.TryParseExact(item.ObjectKey.Substring(prefix.Length, 32), "N", out _);
    }

    internal static async Task Verify(Stream input, Stream destination, Snapshot item, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        long total = 0;
        int count;
        while ((count = await input.ReadAsync(buffer, ct)) > 0)
        {
            total += count;
            if (total > item.Bytes) throw new SafeError("Unexpected snapshot size.");
            hash.AppendData(buffer, 0, count);
            await destination.WriteAsync(buffer.AsMemory(0, count), ct);
        }
        if (total != item.Bytes || !string.Equals(Convert.ToHexStringLower(hash.GetHashAndReset()), item.Digest, StringComparison.Ordinal))
            throw new SafeError("Snapshot integrity verification failed.");
        destination.Position = 0;
    }

    internal static async Task<IResult> Download(HttpContext ctx, Sessions sessions, IAntiforgery csrf, Store db,
        Vault vault, Scratch scratch, IPasswordHasher<Admin> hasher)
    {
        if (!sessions.Valid(ctx.User)) return Results.Forbid();
        if (!await csrf.IsRequestValidAsync(ctx)) return Results.BadRequest();
        var form = await ctx.Request.ReadFormAsync(ctx.RequestAborted);
        var admin = await db.Admins.SingleAsync(ctx.RequestAborted);
        if (form["password"].ToString() is not { Length: > 0 and <= 1024 } password ||
            hasher.VerifyHashedPassword(admin, admin.Hash, password) == PasswordVerificationResult.Failed)
            return Results.BadRequest("Check the local administrator password.");
        var key = form["snapshot"].ToString();
        if (key.Length is 0 or > 512) return Results.BadRequest();
        if (!await Transfers.WaitAsync(0, ctx.RequestAborted)) return Results.StatusCode(429);
        FileStream? staged = null;
        var transferring = false;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
            limit.CancelAfter(TimeSpan.FromMinutes(15));
            var ct = limit.Token;
            var settings = await ManagerBackups.Read(db, vault, ct);
            var item = await Verified(db, settings).SingleOrDefaultAsync(s => s.ObjectKey == key, ct);
            if (settings.Stream == "" || item == null || !Matches(settings, item))
                return Results.NotFound("No eligible snapshot at the saved destination.");
            using var client = EtcdSnapshots.Client(settings);
            using var obj = await client.GetObjectAsync(settings.Bucket, item.ObjectKey, ct);
            if (obj.ContentLength != item.Bytes) return Results.Conflict("Snapshot size changed. Verify the S3 object.");
            var path = Path.Combine(scratch.Root, "etcd-" + Guid.NewGuid().ToString("N"));
            var options = new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.ReadWrite,
                Share = FileShare.None,
                Options = FileOptions.DeleteOnClose | FileOptions.Asynchronous
            };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            staged = new FileStream(path, options);
            // On POSIX, unlink immediately so a process crash cannot leave a
            // plaintext snapshot behind while the file descriptor is open.
            if (!OperatingSystem.IsWindows()) File.Delete(path);
            await Verify(obj.ResponseStream, staged, item, ct);
            if (!sessions.Valid(ctx.User) || (await ManagerBackups.Read(db, vault, ct)).Revision != settings.Revision)
                return Results.Conflict("Session or backup settings changed. Refresh and try again.");
            var download = Results.File(staged, "application/octet-stream", $"etcd-{item.JobId}-{item.Stamp}.snapshot");
            ctx.Response.OnCompleted(() =>
            {
                Transfers.Release();
                return Task.CompletedTask;
            });
            transferring = true;
            staged = null; // ASP.NET Core owns the verified file until the transfer ends.
            return download;
        }
        catch (Exception) { return Results.Conflict("Snapshot unavailable or integrity check failed. Check bucket access, free space and the recorded checksum."); }
        finally
        {
            if (!transferring) Transfers.Release();
            if (staged != null) await staged.DisposeAsync();
        }
    }
}
