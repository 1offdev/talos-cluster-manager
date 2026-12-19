using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Manager;

internal static class VCenterTls
{
    // govmomi creates a new root pool for GOVC_TLS_CA_CERTS. Keep the operator's
    // roots exclusive, and reject partial imports instead of ignoring bad blocks.
    public static string Normalize(string value)
    {
        var rest = value.AsSpan().Trim().TrimStart('\uFEFF').Trim();
        var output = new StringBuilder();
        while (!rest.IsEmpty)
        {
            if (!PemEncoding.TryFind(rest, out var block) || block.Location.Start.Value != 0 ||
                !rest[block.Label].SequenceEqual("CERTIFICATE"))
                throw InvalidPem();
            try
            {
                using var cert = X509Certificate2.CreateFromPem(rest[block.Location]);
                output.Append(cert.ExportCertificatePem()).Append('\n');
            }
            catch (CryptographicException) { throw InvalidPem(); }
            rest = rest[block.Location.End..].TrimStart();
        }
        return output.Length > 0 ? output.ToString() : throw InvalidPem();
    }

    static SafeError InvalidPem() => new("Invalid trusted CA PEM. Paste complete public CERTIFICATE blocks only, including the BEGIN and END lines.");

    public static Uri? SandboxProxy()
    {
        var proxy = Environment.GetEnvironmentVariable("HTTPS_PROXY") ?? Environment.GetEnvironmentVariable("https_proxy");
        return Uri.TryCreate(proxy, UriKind.Absolute, out var address) && address.Host == "gateway.docker.internal"
            && address.Port == 3128 ? address : null;
    }

    public static void UseOriginCertificate(Dictionary<string, string> env, Uri endpoint)
    {
        // The Docker forward proxy replaces the VMware leaf. Use the sandbox's
        // policy-enforced transparent route for this govc target only.
        var current = Environment.GetEnvironmentVariable("NO_PROXY") ?? Environment.GetEnvironmentVariable("no_proxy");
        var target = $"{endpoint.IdnHost}:{endpoint.Port}";
        if (endpoint.HostNameType == UriHostNameType.IPv6) target = $"[{endpoint.IdnHost}]:{endpoint.Port}";
        env["NO_PROXY"] = env["no_proxy"] = string.IsNullOrEmpty(current) ? target : $"{current},{target}";
    }

    // SafeError may include inventory details. Retain only recognized failure categories.
    internal static string Advice(Exception error)
    {
        if (error is not SafeError) return OperationLog.Reason(error);
        bool Starts(string text) => error.Message.StartsWith(text, StringComparison.Ordinal);
        if (Starts(ImportAccess.Denied))
            return ImportAccess.KnownIds(error.Message) is { Length: > 0 } ids
                ? $"OVA import denied. Check {string.Join(", ", ids)} in vCenter."
                : "OVA import denied. Check the failed deployment task in vCenter for privilege details.";
        if (Starts("vCenter rejected")) return "Check the service account credentials and SSO domain.";
        if (Starts("vCenter denied")) return "Check effective privileges and inheritance on the selected inventory.";
        if (Starts("Invalid trusted CA")) return "Paste complete public CA certificate blocks in PEM format.";
        if (Starts("TLS hostname")) return "TLS name mismatch. Check the certificate subject alternative names.";
        if (Starts("TLS certificate expired")) return "Check certificate validity dates and the manager clock.";
        if (Starts("TLS certificate chain")) return "Check CA trust, intermediate certificates and TLS interception.";
        if (Starts("TLS")) return "Check server TLS support and CA trust.";
        if (Starts("vCenter DNS")) return "DNS lookup failed. Check name resolution from the manager.";
        if (Starts("Proxy") || Starts("The proxy") || Starts("The sandbox proxy") || Starts("Sandbox proxy"))
            return "Check HTTPS proxy access, network policy and upstream connectivity.";
        if (Starts("vCenter connection") || Starts("No network route") || Starts("vCenter refused") || Starts("vCenter is unreachable"))
            return "Check the vCenter service, HTTPS port, network routing and firewall.";
        return "Check vCenter tasks, inventory visibility, permissions and available capacity.";
    }

    // Never return raw stderr. govc can include request data in errors.
    public static string? Explain(string error)
    {
        bool Has(string value) => error.Contains(value, StringComparison.OrdinalIgnoreCase);
        if (Has("proxyconnect") || Has("proxy authentication") || Has("407 Proxy") || Has("proxy error"))
            return "Proxy connection failed. Check sandbox network policy and the HTTPS proxy.";
        if (Has("502 Bad Gateway") || Has("504 Gateway Timeout"))
            return "The proxy or gateway could not reach vCenter. Check host routing, sandbox access and upstream TLS.";
        if (Has("expired") || Has("not yet valid"))
            return "TLS certificate expired or not yet valid. Check the server and CA validity dates and system clock.";
        if (Has("certificate is valid for") || Has("wanted to match") || Has("cannot validate certificate for") || Has("legacy Common Name") || Has("doesn't contain any IP SANs"))
            return "TLS hostname or IP mismatch. Use an address in the vCenter certificate's subject alternative names.";
        if (Has("unknown authority") || Has("not authorized to sign") || Has("certificate chain"))
            return "TLS certificate chain is untrusted. Check the issuing CA, intermediate certificates and whether a proxy replaces the server certificate.";
        if (Has("x509") || Has("certificate") || Has("tls:"))
            return "TLS handshake or certificate validation failed. Check server TLS support, certificate usage and the CA bundle.";
        if (Has("no such host") || Has("server misbehaving"))
            return "vCenter DNS lookup failed. Check the hostname and sandbox DNS.";
        if (Has("no route to host") || Has("network is unreachable"))
            return "No network route to vCenter. Check the host LAN, VPN and sandbox network access.";
        if (Has("connection refused"))
            return "vCenter refused the connection. Check the HTTPS port and service.";
        if (Has("timeout") || Has("timed out") || Has("deadline exceeded"))
            return "vCenter connection timed out. Check routing and firewall rules.";
        if (Has("EOF") || Has("connection reset") || Has("broken pipe"))
            return "The vCenter connection closed unexpectedly. Check network policy, routing and TLS interception.";
        return null;
    }

    // An intercepted TLS connection can hide a host-side routing failure.
    // Probe only the public landing page, never /sdk or an authenticated request.
    public static async Task<string?> DiagnoseGateway(Uri endpoint, Uri proxy, CancellationToken ct)
    {
        using var handler = new HttpClientHandler
        {
            Proxy = new System.Net.WebProxy(proxy),
            AllowAutoRedirect = false,
            UseCookies = false
        };
        using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(5), MaxResponseContentBufferSize = 4096 };
        try
        {
            using var response = await client.GetAsync(new Uri(endpoint, "/"), ct);
            if ((int)response.StatusCode is not (502 or 504 or 403)) return null;
            var message = await response.Content.ReadAsStringAsync(ct);
            if (message.Contains("no route to host", StringComparison.OrdinalIgnoreCase))
                return "The sandbox proxy reports no route to vCenter. Check the Mac's Local Network permission for Docker and the sandbox daemon, LAN routing and VPN.";
            if (message.Contains("Approval required for") || message.Contains("Blocked by"))
                return "The sandbox proxy blocked the vCenter request. Check sbx policy log and pending network approvals on the host.";
            if (message.Contains("sbx proxy:") && Explain(message) is { } detail)
                return "Sandbox proxy upstream failure. " + detail;
        }
        catch (HttpRequestException) { /* Keep the original govc diagnosis. */ }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        return null;
    }
}
