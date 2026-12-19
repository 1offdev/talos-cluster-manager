using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.Features;

namespace Manager;

internal sealed partial class ArtifactStore
{
    private string Temporary() => Path.Combine(cache, Guid.NewGuid().ToString("N") + ".partial");

    private string Publish(Artifact item, string staging, string digest)
    {
        RequireSpace(0);
        var destination = Local(item, digest);
        File.Move(staging, destination, true);
        return destination;
    }

    internal IDisposable UseImages()
    {
        Interlocked.Increment(ref imageUsers);
        return new ImageLease(this);
    }

    private sealed class ImageLease(ArtifactStore owner) : IDisposable
    {
        public void Dispose() => Interlocked.Decrement(ref owner.imageUsers);
    }

    private void Remove(Artifact item, string path)
    {
        if (item.Image != null && Volatile.Read(ref imageUsers) != 0)
            throw new SafeError("An image may be in use. Wait for deployment to finish.");
        File.Delete(path);
    }

    internal Task Clear(string id, CancellationToken ct)
    {
        Enter();
        try
        {
            ct.ThrowIfCancellationRequested();
            var item = ArtifactCatalog.Get(id);
            foreach (var digest in item.Digests) Remove(item, Local(item, digest));
            log.Write(LogLevel.Information, "Manager", $"Administrator cleared {item.Id} from the local cache.");
            return Task.CompletedTask;
        }
        finally { gate.Release(); }
    }

    internal async Task<string> Fetch(string id, CancellationToken ct, string? copyTo = null)
    {
        await gate.WaitAsync(ct);
        try
        {
            RequireReadable();
            var item = ArtifactCatalog.Get(id);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMinutes(15));
            var path = await Acquire(item, deadline.Token);
            if (copyTo != null)
            {
                if (item.Id.StartsWith("cli-", StringComparison.Ordinal)) RequireSpace(new FileInfo(path).Length);
                File.Copy(path, copyTo);
            }
            return path;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not SafeError) { throw new SafeError(Failure(ex)); }
        finally { gate.Release(); }
    }

    internal async Task ExtractClient(Stream input, string path, long length, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            RequireSpace(length);
            await ArtifactDownloads.Copy(input, path, length, ct);
        }
        finally { gate.Release(); }
    }

    private async Task<string> Acquire(Artifact item, CancellationToken ct)
    {
        foreach (var digest in item.Digests)
        {
            var path = Local(item, digest);
            if (File.Exists(path) && await ArtifactDownloads.Verify(item, path, ct) == digest) return path;
        }
        if (settings.S3 is { } bucket)
        {
            foreach (var digest in item.Digests)
            {
                if (await bucket.Size(digest, ct) is not long bytes) continue;
                if (bytes <= 0 || bytes > item.Limit) throw new SafeError("Unexpected S3 object size.");
                return await Restore(item, digest, bytes, ct);
            }
        }
        RequireSpace(item.Limit);
        var staging = Temporary();
        try
        {
            if (settings.Mirror != "")
            {
                try
                {
                    await ArtifactDownloads.Transfer(item, new Uri($"{settings.Mirror}/{item.Digest}"), staging, true, ct);
                    return await Cache(item, staging, ct);
                }
                catch (Exception e) when (!settings.MirrorOnly && !ct.IsCancellationRequested && e is HttpRequestException or SafeError)
                {
                    File.Delete(staging);
                    log.Write(LogLevel.Warning, "Manager", $"Mirror failed for {item.Id}. Trying official source.");
                }
            }
            await ArtifactDownloads.Official(item, staging, ct);
            return await Cache(item, staging, ct);
        }
        finally { File.Delete(staging); }
    }

    private async Task<string> Cache(Artifact item, string staging, CancellationToken ct)
    {
        var digest = await ArtifactDownloads.Verify(item, staging, ct);
        var path = Publish(item, staging, digest);
        if (settings.S3 != null)
        {
            remote = null;
            try { await Bucket.Put(digest, path, ct); }
            catch (SafeError e)
            {
                status = $"Cached {item.Label} locally only. {e.Message}";
                log.Write(LogLevel.Warning, "Manager", status);
            }
        }
        return path;
    }

    internal async Task Import(Artifact item, Stream source, long length, CancellationToken ct)
    {
        Enter();
        var staging = Temporary();
        try
        {
            RequireReadable();
            RequireSpace(length);
            await ArtifactDownloads.Copy(source, staging, length, ct);
            await Cache(item, staging, ct);
            log.Write(LogLevel.Information, "Manager", $"Administrator uploaded and verified {item.Id}.");
        }
        finally { gate.Release(); File.Delete(staging); }
    }

    internal static async Task<IResult> Upload(string id, HttpContext context, ArtifactStore store,
        Sessions sessions, IAntiforgery csrf, CancellationToken ct)
    {
        var request = context.Request;
        if (!sessions.Valid(context.User) || request.ContentType != "application/octet-stream" ||
            !await csrf.IsRequestValidAsync(context)) return Results.Forbid();
        if (ArtifactCatalog.Items.SingleOrDefault(i => i.Id == id) is not { } item ||
            request.ContentLength is not long length || length <= 0 || length > item.Limit) return Results.BadRequest();
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } body)
            body.MaxRequestBodySize = length;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(15));
        try
        {
            await store.Import(item, request.Body, length, deadline.Token);
            return Results.NoContent();
        }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            return Results.UnprocessableEntity(new { error = Failure(e) });
        }
    }
}
