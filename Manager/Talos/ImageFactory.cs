using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Manager;

internal static class ImageFactory
{
    // https://docs.siderolabs.com/talos/v1.14/platform-specific-installations/virtualized-platforms/vmware
    // POST /schematics with only siderolabs/vmtoolsd-guest-agent. Pin the exact bytes
    // retrieved over TLS after verifying disk.ovf and disk.vmdk against disk.mf.
    internal const string Schematic = "903b2da78f99adef03cbbd4df6714563823f63218508800751560d3bc3557e40";
    internal const string Step = "Verifying VMware OVA";
    internal static string Url(Release release) => $"https://factory.talos.dev/image/{Schematic}/{release.Version}/vmware-amd64.ova";

    private static readonly HttpRequestOptionsKey<string> TlsFailure = new("ImageTlsFailure");

    internal static void Register(IServiceCollection services) =>
        services.AddHttpClient("TalosImages").ConfigurePrimaryHttpMessageHandler(Handler).RemoveAllLoggers();

    internal static HttpClientHandler Handler() => new()
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            ServerCertificateCustomValidationCallback = (request, _, chain, errors) =>
            {
                if (errors == SslPolicyErrors.None) return true;
                var reason = errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch)
                    ? "TLS certificate hostname mismatch"
                    : chain?.ChainStatus.Any(s => s.Status.HasFlag(X509ChainStatusFlags.NotTimeValid)) == true
                        ? "TLS certificate expired or not yet valid. Check the manager clock"
                        : "TLS certificate verification failed. Check the certificate chain and proxy CA trust on the manager";
                request.Options.Set(TlsFailure, reason);
                return false;
            }
        };

    internal static Task<string> Acquire(IHttpClientFactory clients, CancellationToken ct, string? cache = null, string version = TalosEngine.Version)
    {
        var release = Release.Get(version);
        return Publish(cache, release, true, path => Download(clients, path, release, ct), ct);
    }

    internal static Task<string> Import(Stream source, Release release, CancellationToken ct, string? cache = null) =>
        Publish(cache, release, false, path => Copy(source, path, release, ct), ct);

    private static async Task<string> Publish(string? cache, Release release, bool reuse, Func<string, Task> write, CancellationToken ct)
    {
        cache ??= Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "talos-manager");
        try
        {
            Directory.CreateDirectory(cache);
            if (reuse)
            {
                foreach (var pin in release.Digests)
                {
                    var cached = Path.Combine(cache, pin + ".ova");
                    if (File.Exists(cached) && await Digest(cached, release, ct) == pin) return cached;
                }
            }

            var staging = Path.Combine(cache, Guid.NewGuid().ToString("N") + ".partial");
            try
            {
                await write(staging);
                var digest = await Digest(staging, release, ct);
                if (digest == null || !release.Digests.Contains(digest)) throw VerificationError();
                var destination = Path.Combine(cache, digest + ".ova");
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
        using var client = clients.CreateClient("TalosImages");
        await Download(client, staging, release, ct);
    }

    internal static async Task Download(HttpClient client, string staging, Release release, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(15));
        var url = new Uri(Url(release));
        for (var hop = 0; ; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            try
            {
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);
                // Follow only the official HTTPS asset redirect. Its signed query must stay out of diagnostics.
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
                {
                    if (hop != 0 || response.Headers.Location is not
                        { IsAbsoluteUri: true, Scheme: "https", Host: "assets.factory.talos.dev", IsDefaultPort: true, UserInfo: "" } next)
                        throw new SafeError("Unexpected Image Factory redirect. Check proxy policy or upload the matching OVA.");
                    url = next;
                    continue;
                }
                if (!response.IsSuccessStatusCode)
                    throw new SafeError($"OVA download returned HTTP {(int)response.StatusCode} from {url.Host}. Check network policy or upload the matching OVA.");
                if (response.Content.Headers.ContentLength is long length && length != release.Size)
                    throw VerificationError();
                await using var source = await response.Content.ReadAsStreamAsync(limit.Token);
                await Copy(source, staging, release, limit.Token);
                return;
            }
            catch (HttpRequestException e)
            {
                var reason = e.HttpRequestError switch
                {
                    HttpRequestError.NameResolutionError => "DNS lookup failed",
                    HttpRequestError.SecureConnectionError => request.Options.TryGetValue(TlsFailure, out var detail)
                        ? detail : "TLS handshake failed. Check the manager network and HTTPS proxy",
                    HttpRequestError.ProxyTunnelError => "The proxy could not establish an HTTPS tunnel",
                    HttpRequestError.ConnectionError => "Network connection failed",
                    _ => $"HTTP transport failed ({e.HttpRequestError})"
                };
                throw new SafeError($"OVA download from {url.Host} failed. {reason}.");
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new SafeError($"OVA download from {url.Host} timed out. Check the Image Factory connection before retrying.");
            }
        }
    }

    private static async Task Copy(Stream source, string staging, Release release, CancellationToken ct)
    {
        await using var target = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        var chunk = new byte[65536];
        while (true)
        {
            int count;
            try { count = await source.ReadAsync(chunk, ct); }
            catch (IOException) { throw new SafeError("The OVA transfer was interrupted. Check the connection and retry."); }
            if (count == 0) break;
            if (target.Position + count > release.Size) throw VerificationError();
            await target.WriteAsync(chunk.AsMemory(0, count), ct);
        }
    }

    private static SafeError VerificationError() =>
        new("VMware OVA failed integrity verification. Check the Factory release and pinned SHA-256 before retrying.");

    private static async Task<string?> Digest(string path, Release release, CancellationToken ct)
    {
        await using var file = File.OpenRead(path);
        return file.Length == release.Size ? Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct)) : null;
    }
}
