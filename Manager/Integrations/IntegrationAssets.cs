using System.Security.Cryptography;

namespace Manager;

internal sealed class ReleaseDownloadError(string reason) : SafeError(Prefix + reason)
{
    internal const string Prefix = "Release download stopped before cluster changes. ";
}

internal static class IntegrationAssets
{
    internal const string Client = "IntegrationAssets";

    internal static void Register(IServiceCollection services) =>
        services.AddHttpClient(Client, client => client.DefaultRequestHeaders.UserAgent.ParseAdd("Talos-Cluster-Manager"))
            .ConfigurePrimaryHttpMessageHandler(CreateHandler).RemoveAllLoggers();

    internal static HttpClientHandler CreateHandler() => new() { AllowAutoRedirect = false, UseCookies = false };

    internal static async Task<byte[]> Fetch(HttpClient client, AddOn app, CancellationToken ct)
    {
        var url = new Uri(app.Url);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        try
        {
            while (true)
            {
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
                // GitHub signs a temporary URL. Never log its query or follow redirects beyond the release CDN.
                if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308)
                {
                    if (url.Host != "github.com" || response.Headers.Location is not
                        { IsAbsoluteUri: true, Scheme: "https", Host: "release-assets.githubusercontent.com", IsDefaultPort: true, UserInfo: "" } asset)
                        throw new ReleaseDownloadError($"Unexpected redirect from {url.Host}. Check the release URL and HTTPS proxy.");
                    url = asset;
                    continue;
                }
                if (response.StatusCode != System.Net.HttpStatusCode.OK)
                    throw new ReleaseDownloadError($"HTTP {(int)response.StatusCode} from {url.Host}. Check release availability and network policy.");
                await response.Content.LoadIntoBufferAsync(16 * 1024 * 1024, timeout.Token);
                var bytes = await response.Content.ReadAsByteArrayAsync(timeout.Token);
                if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != app.Sha256)
                    throw new ReleaseDownloadError("Release digest mismatch. Check the release source and network proxy before retrying.");
                return bytes;
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ReleaseDownloadError($"Download timed out from {url.Host}. Check connectivity and retry.");
        }
        catch (HttpRequestException e)
        {
            var reason = e.HttpRequestError switch
            {
                HttpRequestError.NameResolutionError => "DNS lookup failed",
                HttpRequestError.SecureConnectionError => "TLS handshake failed. Check certificate trust and the manager clock",
                HttpRequestError.ProxyTunnelError => "HTTPS proxy tunnel failed",
                HttpRequestError.ConnectionError => "Network connection failed",
                HttpRequestError.ConfigurationLimitExceeded => "Release exceeds the 16 MiB size limit",
                _ => $"HTTP transport failed ({e.HttpRequestError})"
            };
            throw new ReleaseDownloadError($"{url.Host} · {reason}.");
        }
    }
}
