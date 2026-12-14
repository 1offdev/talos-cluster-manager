using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Manager;

// Only the editor ever holds an incomplete credential. Never return saved values to a circuit.
internal sealed class WebhookHeader
{
    public string Name { get; set; } = "";
    public string Value { get; set; } = "";
}

internal sealed class WebhookCredentials
{
    public string Mode { get; set; } = "None";
    public string User { get; set; } = "";
    public string Secret { get; set; } = "";
    public string Certificate { get; set; } = "";
    public List<WebhookHeader> Headers { get; set; } = [];

    private static bool Printable(string value) => value.Length is > 0 and <= 4096 &&
        value == value.Trim() && value.All(c => c is >= ' ' and <= '~');

    internal void Validate()
    {
        if (Mode != "Headers" && Headers.Count != 0 || Mode != "MutualTls" && Certificate != "" ||
            Mode != "Basic" && User != "" || Mode is "None" or "Headers" && Secret != "")
            throw new SafeError("Clear unused credentials or select the matching authentication method.");

        switch (Mode)
        {
            case "None": return;
            case "Bearer":
            case "ApiKey":
                if (!Printable(Secret) || Secret.Contains(' '))
                    throw new SafeError("Enter a token of up to 4,096 visible ASCII characters without spaces.");
                return;
            case "Basic":
                if (User.Length is < 1 or > 256 || User.Contains(':') || User.Any(char.IsControl) ||
                    Secret.Length is < 1 or > 4096 || Secret.Any(char.IsControl))
                    throw new SafeError("Enter a username without a colon and a nonempty password. Remove control characters.");
                return;
            case "Hmac":
                if (Secret.Length is < 1 or > 4096 || Secret.Any(char.IsControl))
                    throw new SafeError("Enter the HMAC signing secret without line breaks or control characters.");
                return;
            case "Headers":
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                if (Headers.Count is < 1 or > 4) throw new SafeError("Enter one to four custom headers.");
                foreach (var header in Headers)
                {
                    var name = header.Name.ToLowerInvariant();
                    if (!Regex.IsMatch(name, @"\Ax-[a-z0-9][a-z0-9-]{0,61}\z") ||
                        name.StartsWith("x-forwarded-", StringComparison.Ordinal) ||
                        name.StartsWith("x-original-", StringComparison.Ordinal) ||
                        name is "x-real-ip" or "x-http-method-override" or "x-rewrite-url" ||
                        !names.Add(name) || !Printable(header.Value))
                        throw new SafeError("Use unique X- header names, no proxy overrides and printable ASCII values without surrounding spaces.");
                }
                return;
            case "MutualTls":
                using (ClientCertificate()) return;
            default: throw new SafeError("Choose a webhook authentication method.");
        }
    }

    internal X509Certificate2 ClientCertificate()
    {
        if (Certificate.Length is < 1 or > 32768 || Secret.Length is < 1 or > 32768)
            throw new SafeError("Provide a client certificate and private key, each at most 32 KiB.");
        X509Certificate2 cert;
        try { cert = X509Certificate2.CreateFromPem(Certificate, Secret); }
        catch (Exception e) when (e is ArgumentException or CryptographicException)
        {
            throw new SafeError("Check the PEM certificate and matching unencrypted PEM private key.");
        }
        var now = DateTime.UtcNow;
        if (cert.NotBefore.ToUniversalTime() <= now && now < cert.NotAfter.ToUniversalTime() &&
            cert.Extensions.OfType<X509KeyUsageExtension>().All(e => e.KeyUsages.HasFlag(X509KeyUsageFlags.DigitalSignature)) &&
            cert.Extensions.OfType<X509EnhancedKeyUsageExtension>().All(e => e.EnhancedKeyUsages.Cast<Oid>().Any(oid =>
                oid.Value is "1.3.6.1.5.5.7.3.2" or "2.5.29.37.0"))) return cert;
        cert.Dispose();
        throw new SafeError("Use a currently valid certificate that permits TLS client authentication and digital signatures.");
    }

    internal void Apply(HttpRequestMessage request, byte[] payload, DateTimeOffset sent)
    {
        switch (Mode)
        {
            case "Bearer": request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Secret); break;
            case "Basic":
                var encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{User}:{Secret}"));
                request.Headers.Authorization = new AuthenticationHeaderValue("Basic", encoded);
                break;
            case "ApiKey": request.Headers.Add("X-API-Key", Secret); break;
            case "Headers":
                foreach (var header in Headers) request.Headers.Add(header.Name, header.Value);
                break;
            case "Hmac":
                {
                    var stamp = sent.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
                    using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(Secret));
                    hmac.AppendData(Encoding.ASCII.GetBytes(stamp + "."));
                    hmac.AppendData(payload);
                    request.Headers.Add("X-Talos-Timestamp", stamp);
                    request.Headers.Add("X-Talos-Signature", "sha256=" + Convert.ToHexStringLower(hmac.GetHashAndReset()));
                    break;
                }
            case "None" or "MutualTls": break;
            default: throw new SafeError("Unknown webhook authentication method.");
        }
    }
}

// Keep the destination and credentials in the same protected value. Recovery already clears this
// column, and old URL-only settings remain usable without a schema migration.
internal sealed class WebhookDestination(string url, WebhookCredentials credentials)
{
    public string Url { get; } = url;
    public WebhookCredentials Credentials { get; } = credentials;

    internal string Seal(Vault vault) => vault.Seal("alert-webhook", JsonSerializer.Serialize(this));

    internal static WebhookDestination Open(Vault vault, string value)
    {
        var raw = vault.Open("alert-webhook", value);
        return raw.StartsWith('{') ? JsonSerializer.Deserialize<WebhookDestination>(raw)! : new(raw, new());
    }

    internal static string? Resolve(Vault vault, RuleRow saved, string format, string endpoint, WebhookCredentials credentials)
    {
        if (credentials.Mode == "Keep")
        {
            if (saved.Endpoint == null || endpoint != "" || JsonSerializer.Deserialize<AlertRules>(saved.Settings)!.Format != format)
                throw new SafeError("Enter fresh credentials when replacing the webhook URL or changing format.");
            return saved.Endpoint;
        }

        credentials.Validate();
        if (endpoint == "" && saved.Endpoint == null)
        {
            if (credentials.Mode != "None") throw new SafeError("Enter the HTTPS webhook URL before adding credentials.");
            return null;
        }
        if (endpoint == "")
        {
            var previous = Open(vault, saved.Endpoint!);
            if (credentials.Mode == "None" && previous.Credentials.Mode == "None") return saved.Endpoint;
            endpoint = previous.Url;
        }
        AlertWebhook.Validate(endpoint);
        return new WebhookDestination(endpoint, credentials).Seal(vault);
    }
}
