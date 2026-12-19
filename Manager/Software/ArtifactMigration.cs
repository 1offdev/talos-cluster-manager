using System.Security.Cryptography;

namespace Manager;

internal record MigrationFile(string Label, string Digest, long Bytes, bool AlreadyLocal, string Id);
internal record MigrationPlan(Guid Revision, bool ToS3, MigrationFile[] Files, long UsedBytes, long FreeBytes, int LimitMiB)
{
    internal int Count => Files.Length;
    internal long Bytes => Files.Sum(f => f.Bytes);
    internal long AdditionalBytes => ToS3 ? 0 : Files.Where(f => !f.AlreadyLocal).Sum(f => f.Bytes);
    internal long ReserveBytes => ArtifactStore.ReserveBytes;
    internal string Detail => ToS3 ? "Each upload is read back and verified before local removal."
        : Capacity(AdditionalBytes, UsedBytes, FreeBytes, LimitMiB) ?? "Fits within the cache limit and preserves 1 GiB of free disk space.";
    internal bool Fits => ToS3 || Capacity(AdditionalBytes, UsedBytes, FreeBytes, LimitMiB) == null;

    internal static string? Capacity(long additional, long used, long free, int limitMiB)
    {
        if (used < 0 || free < 0) return "Cannot determine cache or disk usage. Check storage access.";
        if (additional > ((long)limitMiB << 20) - used)
            return "Local cache limit exceeded. Remove cached files or raise the limit in source settings.";
        if (additional > free - ArtifactStore.ReserveBytes)
            return "Insufficient disk space. Free space on the cache volume to retain the 1 GiB reserve.";
        return null;
    }
}

internal sealed partial class ArtifactStore
{
    private ArtifactBucket Bucket => settings.S3 ?? throw new SafeError("Configure S3 storage first.");

    private void RequireSpace(long bytes)
    {
        if (MigrationPlan.Capacity(bytes, UsedBytes, FreeBytes, settings.LimitMiB) is { } reason)
            throw new SafeError(reason);
    }

    internal async Task RefreshBucket(CancellationToken ct)
    {
        Enter();
        try { await Inspect(ct); }
        finally { gate.Release(); }
    }

    private async Task<Dictionary<string, long>> Inspect(CancellationToken ct)
    {
        remote = null;
        var bucket = Bucket;
        var sizes = new Dictionary<string, long>();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        foreach (var item in items)
        foreach (var digest in item.Digests)
        {
            if (await bucket.Size(digest, deadline.Token) is not long size) continue;
            if (size <= 0 || size > item.Limit || item.Image != null && size != item.Image.Size)
                throw new SafeError($"Unexpected S3 size for {item.Label} {item.Version}. Check the object before continuing.");
            sizes[digest] = size;
        }
        return remote = sizes;
    }

    internal async Task<MigrationPlan> Preview(bool toS3, CancellationToken ct)
    {
        Enter();
        try { return await Plan(toS3, ct); }
        finally { gate.Release(); }
    }

    private async Task<MigrationPlan> Plan(bool toS3, CancellationToken ct)
    {
        var sizes = await Inspect(ct);
        var files = new List<MigrationFile>();
        foreach (var item in items)
        foreach (var digest in item.Digests)
        {
            var path = Local(item, digest);
            var local = File.Exists(path);
            if (toS3 ? !local : !sizes.ContainsKey(digest)) continue;
            if (local && await ArtifactDownloads.Verify(item, path, ct) != digest)
                throw new SafeError($"Incorrect local digest for {item.Label}. Remove the invalid copy first.");
            var bytes = local ? new FileInfo(path).Length : sizes[digest];
            if (sizes.TryGetValue(digest, out var size) && size != bytes)
                throw new SafeError($"Conflicting S3 size for {item.Label}.");
            files.Add(new($"{item.Label} {item.Version}", digest, bytes, local, item.Id));
        }
        return new(settings.Revision, toS3, files.ToArray(), UsedBytes, FreeBytes, settings.LimitMiB);
    }

    private async Task Transfer(MigrationPlan plan, CancellationToken ct)
    {
        status = "Rechecking sizes and available space";
        var current = await Plan(plan.ToS3, ct);
        if (!current.Files.SequenceEqual(plan.Files)) throw new SafeError("The selection changed since preview.");
        if (!current.Fits) throw new SafeError(current.Detail);
        var done = 0;
        foreach (var file in current.Files)
        {
            ct.ThrowIfCancellationRequested();
            status = $"Transferring {++done} of {current.Count} · {file.Label}";
            var item = items.Single(i => i.Id == file.Id);
            var path = Local(item, file.Digest);
            if (plan.ToS3)
            {
                if (!remote!.ContainsKey(file.Digest)) await Bucket.Put(file.Digest, path, ct);
                // Verify remote bytes without allocating another local copy.
                using var hash = SHA256.Create();
                await using var sink = new CryptoStream(Stream.Null, hash, CryptoStreamMode.Write);
                if (!await Bucket.Get(file.Digest, sink, file.Bytes, ct))
                    throw new SafeError("S3 object missing after upload. Local file retained.");
                await sink.FlushFinalBlockAsync(ct);
                if (Convert.ToHexStringLower(hash.Hash!) != file.Digest)
                    throw new SafeError("S3 checksum mismatch. Local file retained.");
                remote = new(remote) { [file.Digest] = file.Bytes };
                if (await ArtifactDownloads.Verify(item, path, ct) != file.Digest)
                    throw new SafeError("Local file changed during upload.");
                Remove(item, path);
            }
            else if (!file.AlreadyLocal)
            {
                await Restore(item, file.Digest, file.Bytes, ct);
            }
        }
        var unit = done == 1 ? "file" : "files";
        status = plan.ToS3 ? $"Moved {done} verified {unit} to S3." : $"Verified {done} {unit} locally. S3 objects were retained.";
    }

    private async Task<string> Restore(Artifact item, string digest, long bytes, CancellationToken ct)
    {
        RequireSpace(bytes);
        var staging = Temporary();
        try
        {
            await using (var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
                if (!await Bucket.Get(digest, file, bytes, ct) || file.Length != bytes)
                    throw new SafeError("S3 object missing or size changed.");
            if (await ArtifactDownloads.Verify(item, staging, ct) != digest)
                throw new SafeError("S3 checksum mismatch.");
            return Publish(item, staging, digest);
        }
        finally { File.Delete(staging); }
    }
}
