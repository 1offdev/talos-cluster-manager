using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Manager;

internal static class EtcdRecovery
{
    private static readonly SemaphoreSlim Transfers = new(2);
    internal sealed record Snapshot(string ObjectKey, int JobId, long Stamp, string ClusterName, string Vip,
        string TalosVersion, string KubernetesVersion, long Bytes, string Digest, string Stream,
        string? SourceJson = null, long? EtcdRevision = null);

    internal sealed record Control(string Name, string? Id, string? Ip, string? Fingerprint);

    internal static Control[] Controls(Job job)
    {
        var endpoint = job.Plan.VCenter;
        return job.Nodes.Where(n => n.Control && !n.Removed).Select(n =>
        {
            var fingerprint = n.Id == null || n.DiskIdentity == null ? null :
                Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { endpoint, n.Id, n.DiskIdentity })));
            return new Control(n.Name, n.Id, n.Ip, fingerprint);
        }).ToArray();
    }

    internal static string? Review(Snapshot item, Job? current, Control[] captured)
    {
        if (current == null || current.Name != item.ClusterName || current.Vip != item.Vip || current.Plan.Imported)
            return "No matching managed deployment. Establish the original cluster identity independently.";
        if (current.Status != "Complete")
            return $"Deployment state is {current.Status}. Reconcile pending work before recovery.";
        if (!current.HasTalosconfig || !current.HasKubeconfig)
            return "A client configuration is missing. Secure working credentials before proceeding.";
        var controls = Controls(current);
        if (captured.Length is not (1 or 3) || captured.Any(n => n.Fingerprint == null))
            return "No complete control-plane record at capture. Verify original VM identities independently.";
        if (controls.Length != captured.Length || captured.Any(n => !controls.Any(live =>
            live.Name == n.Name && live.Fingerprint == n.Fingerprint)))
            return "Recorded control-plane identity changed. Reconcile the VM and disk inventory before recovery.";
        if (current.Plan.TalosVersion != item.TalosVersion || current.Plan.KubernetesVersion != item.KubernetesVersion)
            return "Recorded versions changed since capture. Verify snapshot compatibility before recovery.";
        if (captured.Any(n => n.Ip == null || !controls.Any(live => live.Id == n.Id && live.Ip == n.Ip)))
            return "Recorded addresses changed. Verify DHCP and VM identity before using any address.";
        return null;
    }

    // Keep the destination identity without credentials. A database recovery
    // starts a fresh stream but can still retrieve its verified predecessor.
    internal static string Destination(BackupSettings settings) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n',
            settings.Endpoint, settings.Region, settings.Bucket, settings.Prefix, settings.PathStyle.ToString()))));

    internal static async Task Record(Store db, BackupSettings settings, Job job, string key, long bytes, byte[] hash, CancellationToken ct, long? etcdRevision = null)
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
        var source = JsonSerializer.Serialize(Controls(job));
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO EtcdSources(ObjectKey,SourceJson,EtcdRevision) VALUES({key},{source},{etcdRevision})
            """, ct);
        await tx.CommitAsync(ct);
    }

    internal static IQueryable<Snapshot> Verified(Store db, BackupSettings settings) =>
        db.Database.SqlQuery<Snapshot>($"""
            SELECT c.ObjectKey,c.JobId,c.Stamp,m.ClusterName,m.Vip,m.TalosVersion,m.KubernetesVersion,m.Bytes,m.Digest,c.Stream,s.SourceJson,s.EtcdRevision
            FROM EtcdCopies c JOIN EtcdIntegrity m ON c.ObjectKey=m.ObjectKey
            LEFT JOIN EtcdSources s ON s.ObjectKey=c.ObjectKey
            WHERE c.Result='Verified' AND m.Destination={Destination(settings)}
            """);

    private const long MaximumBytes = 8L * 1024 * 1024 * 1024;

    // etcd appends a SHA-256 over the database pages. The digest in our
    // recovery record covers the entire file, including the appended digest.
    internal static bool IsSnapshotLength(long bytes) =>
        bytes is > 512 and <= MaximumBytes && bytes % 512 == SHA256.HashSizeInBytes;

    internal static bool ValidDigest(string digest) =>
        digest.Length == SHA256.HashSizeInBytes * 2 && digest.All(char.IsAsciiHexDigit);

    internal static bool Matches(BackupSettings settings, Snapshot item)
    {
        var prefix = $"{settings.Prefix}/{item.Stream}/etcd/{item.JobId}/{item.Stamp}-";
        return IsSnapshotLength(item.Bytes) && ValidDigest(item.Digest) && item.JobId > 0 && item.Stamp is > 0 and <= 253402300799 &&
            Guid.TryParseExact(item.Stream, "N", out _) &&
            item.ObjectKey.StartsWith(prefix, StringComparison.Ordinal) && item.ObjectKey.EndsWith(".snapshot", StringComparison.Ordinal) &&
            item.ObjectKey.Length == prefix.Length + 32 + ".snapshot".Length &&
            Guid.TryParseExact(item.ObjectKey.Substring(prefix.Length, 32), "N", out _);
    }

    internal static async Task Verify(Stream input, Stream destination, Snapshot item, CancellationToken ct)
    {
        var digest = await Checksum(input, item.Bytes, destination, ct);
        if (!string.Equals(digest, item.Digest, StringComparison.OrdinalIgnoreCase))
            throw new SafeError("The snapshot differs from the recorded SHA-256.");
        destination.Position = 0;
    }

    internal static async Task<string> Checksum(Stream input, long length, Stream? output, CancellationToken ct)
    {
        if (!IsSnapshotLength(length))
            throw new SafeError("Expected an etcd snapshot with a SHA-256 trailer and a size up to 8 GiB.");
        using var pages = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var whole = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[65536];
        long remaining = length - SHA256.HashSizeInBytes;
        while (remaining > 0)
        {
            int count = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, remaining)), ct);
            if (count == 0) throw new SafeError("The snapshot was truncated.");
            remaining -= count;
            pages.AppendData(buffer, 0, count);
            whole.AppendData(buffer, 0, count);
            if (output != null) await output.WriteAsync(buffer.AsMemory(0, count), ct);
        }
        var trailer = new byte[SHA256.HashSizeInBytes];
        try { await input.ReadExactlyAsync(trailer, ct); }
        catch (EndOfStreamException) { throw new SafeError("Incomplete etcd snapshot checksum."); }
        if (!pages.GetHashAndReset().SequenceEqual(trailer) || await input.ReadAsync(buffer.AsMemory(0, 1), ct) != 0)
            throw new SafeError("The embedded etcd checksum or snapshot size is invalid.");
        whole.AppendData(trailer);
        if (output != null) await output.WriteAsync(trailer, ct);
        return Convert.ToHexStringLower(whole.GetHashAndReset());
    }

    internal static async Task Retrieve(BackupSettings settings, Snapshot item, Stream destination, CancellationToken ct)
    {
        if (settings.Stream == "" || !Matches(settings, item))
            throw new SafeError("No matching snapshot at the saved destination.");
        using var client = EtcdSnapshots.Client(settings);
        using var obj = await client.GetObjectAsync(settings.Bucket, item.ObjectKey, ct);
        if (obj.ContentLength != item.Bytes) throw new SafeError("The remote snapshot size changed.");
        await Verify(obj.ResponseStream, destination, item, ct);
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
            var filename = $"etcd-{item.JobId}-{item.Stamp}";
            if (form["operation"] == "record")
            {
                await Audit.Write(db, "admin", "Download", "Issued snapshot record", item.JobId);
                return Results.File(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(item), "application/json", filename + ".json");
            }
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
            await Retrieve(settings, item, staged, ct);
            if (!sessions.Valid(ctx.User) || (await ManagerBackups.Read(db, vault, ct)).Revision != settings.Revision)
                return Results.Conflict("Session or backup settings changed. Refresh and try again.");
            await Audit.Write(db, "admin", "Download", $"Issued verified etcd snapshot {item.Stamp}", item.JobId);
            var download = Results.File(staged, "application/octet-stream", filename + ".snapshot");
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
