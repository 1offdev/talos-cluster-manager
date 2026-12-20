using System.Security.Cryptography;

namespace Manager;

internal static class ArtifactDownloads
{
    private static readonly HttpClient Client = new(IntegrationAssets.CreateHandler())
    {
        Timeout = TimeSpan.FromSeconds(90),
        DefaultRequestHeaders = { { "User-Agent", "Talos-Cluster-Manager" } }
    };

    internal static async Task Official(Artifact item, string path, CancellationToken ct)
    {
        if (item.Image is { } release)
        {
            using var client = new HttpClient(ImageFactory.Handler());
            await ImageFactory.Download(client, path, release, ct);
        }
        else if (item.Integration is { } app)
            await File.WriteAllBytesAsync(path, await IntegrationAssets.Fetch(Client, app, ct), ct);
        else await Transfer(item, new Uri(item.Url), path, false, ct);
        await Verify(item, path, ct);
    }

    internal static async Task<string> Verify(Artifact item, string path, CancellationToken ct)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.LinkTarget != null || info.Length <= 0 || info.Length > item.Limit ||
            item.Image != null && info.Length != item.Image.Size)
            throw new SafeError("Expected an approved regular file of the correct size.");
        await using var file = File.OpenRead(path);
        var digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
        if (!item.Digests.Contains(digest)) throw new SafeError("SHA-256 mismatch. The file was rejected.");
        return digest;
    }

    internal static async Task Copy(Stream source, string path, long limit, CancellationToken ct)
    {
        await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
        var buffer = new byte[81920];
        int count;
        while ((count = await source.ReadAsync(buffer, ct)) > 0)
        {
            if (file.Position + count > limit) throw new SafeError("The file exceeds the allowed size.");
            await file.WriteAsync(buffer.AsMemory(0, count), ct);
        }
    }

    // A health probe only asks for the first byte. Full transfers always run through Verify.
    internal static async Task Transfer(Artifact item, Uri url, string? path, bool mirror, CancellationToken ct)
    {
        var allowed = mirror ? null : url.Host switch
        {
            "github.com" => "release-assets.githubusercontent.com",
            "huggingface.co" => "us.aws.cdn.hf.co",
            "dl.k8s.io" => "cdn.dl.k8s.io",
            "factory.talos.dev" => "assets.factory.talos.dev",
            _ => null
        };
        for (var hop = 0; ; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            if (path == null) request.Headers.Range = new(0, 0);
            using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
            {
                if (hop > 0 || response.Headers.Location is not
                    { IsAbsoluteUri: true, Scheme: "https", IsDefaultPort: true, UserInfo: "" } next || next.Host != allowed)
                    throw new SafeError("Unexpected download redirect. Check the source and network policy.");
                url = next;
                continue;
            }
            if ((int)response.StatusCode != 200 && !(path == null && (int)response.StatusCode == 206))
                throw new SafeError($"Source returned HTTP {(int)response.StatusCode}.");
            if (response.Content.Headers.ContentLength == 0 || response.Content.Headers.ContentLength > item.Limit)
                throw new SafeError("Unexpected download size.");
            if (path == null) return;
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            await Copy(stream, path, item.Limit, ct);
            return;
        }
    }
}
