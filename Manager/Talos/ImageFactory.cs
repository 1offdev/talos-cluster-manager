using System.Security.Cryptography;

namespace Manager;

internal static class ImageFactory
{
    // https://docs.siderolabs.com/talos/v1.14/platform-specific-installations/virtualized-platforms/vmware
    // POST /schematics with only siderolabs/vmtoolsd-guest-agent. Pin the exact bytes
    // retrieved over TLS after verifying disk.ovf and disk.vmdk against disk.mf.
    internal const string Schematic = "903b2da78f99adef03cbbd4df6714563823f63218508800751560d3bc3557e40";
    internal static async Task<string> Acquire(IHttpClientFactory clients, CancellationToken ct, string? cache = null, string version = TalosEngine.Version)
    {
        var release = Release.Get(version);
        cache ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "talos-manager");
        try
        {
            Directory.CreateDirectory(cache);
            var destination = Path.Combine(cache, release.Digest + ".ova");
            if (File.Exists(destination) && await Verified(destination, release, ct))
                return destination;

            var staging = destination + "." + Guid.NewGuid().ToString("N");
            try
            {
                await Download(clients, staging, release, ct);
                if (!await Verified(staging, release, ct)) throw VerificationError();
                File.Move(staging, destination, overwrite: true);
                return destination;
            }
            finally { File.Delete(staging); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new SafeError($"Cannot read or write the OVA cache in ~/.cache/talos-manager (OS error {e.HResult & 0xffff}). Check permissions and allow 242 MiB of free space.");
        }
    }

    private static async Task Download(IHttpClientFactory clients, string staging, Release release, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(15));
        try
        {
            using var client = clients.CreateClient("TalosImages");
            var url = $"https://factory.talos.dev/image/{Schematic}/{release.Version}/vmware-amd64.ova";
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, limit.Token);
            if (!response.IsSuccessStatusCode)
            {
                // The asset redirect has a signed query string. Never include raw URLs or response bodies.
                var host = response.RequestMessage?.RequestUri?.Host switch
                {
                    "factory.talos.dev" => "factory.talos.dev",
                    "assets.factory.talos.dev" => "assets.factory.talos.dev",
                    _ => "Image Factory"
                };
                throw new SafeError($"OVA download returned HTTP {(int)response.StatusCode} from {host}. Check network policy or use the verified local cache.");
            }
            await using var source = await response.Content.ReadAsStreamAsync(limit.Token);
            await using (var target = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true))
            {
                var chunk = new byte[65536];
                while (true)
                {
                    int count;
                    try { count = await source.ReadAsync(chunk, limit.Token); }
                    catch (IOException) { throw new SafeError("The OVA transfer was interrupted. Check the Image Factory connection and retry."); }
                    if (count == 0) break;
                    if (target.Position + count > release.Size)
                        throw VerificationError();
                    await target.WriteAsync(chunk.AsMemory(0, count), limit.Token);
                }
            }

        }
        catch (HttpRequestException e)
        {
            var reason = e.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => "DNS lookup failed",
                HttpRequestError.SecureConnectionError => "TLS negotiation or certificate verification failed",
                HttpRequestError.ProxyTunnelError => "the proxy could not establish an HTTPS tunnel",
                HttpRequestError.ConnectionError => "the network connection failed",
                _ => $"HTTP transport failed ({e.HttpRequestError})"
            };
            throw new SafeError($"OVA download failed because {reason}. Check access to factory.talos.dev and assets.factory.talos.dev.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new SafeError("OVA download timed out. Check the Image Factory connection before retrying.");
        }
    }

    private static SafeError VerificationError() =>
        new("VMware OVA failed integrity verification. Check the Factory release and pinned SHA-256 before retrying.");

    private static async Task<bool> Verified(string path, Release release, CancellationToken ct)
    {
        await using var file = File.OpenRead(path);
        return file.Length == release.Size && Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct)) == release.Digest;
    }
}
