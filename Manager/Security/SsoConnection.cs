using System.Net.Security;
using System.Text.Json;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

namespace Manager;

// Use the same transport for discovery tests and all OIDC backchannel requests.
internal sealed class SsoConnection(string? ca) : DelegatingHandler(Handler(ca))
{
    private sealed class Problem(string guidance, bool post = false) : Exception
    {
        public string Describe(bool callback) => !post ? guidance :
            (callback ? "Token exchange" : "Pushed authorization request (PAR)") + " " + guidance;
    }

    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private const string InvalidCa = "Paste only complete public CA certificates in PEM format, up to 64 KiB. Remove private keys and server certificates.";

    internal static bool ValidIssuer(string issuer) =>
        issuer.Length <= 1024 && Https(issuer) && !issuer.Contains('?');

    private static bool Https(string? address) =>
        Uri.TryCreate(address, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
        uri.UserInfo == "" && uri.Fragment == "" && uri.IsWellFormedOriginalString();

    internal static bool TryCa(string value, out string? ca)
    {
        ca = null;
        if (string.IsNullOrWhiteSpace(value)) return true;
        if (value.Length > 65536) return false;
        try
        {
            var bundle = VCenterTls.Normalize(value);
            var certs = new X509Certificate2Collection();
            certs.ImportFromPem(bundle);
            try
            {
                if (certs.Any(c => !c.Extensions.OfType<X509BasicConstraintsExtension>().Any(e => e.CertificateAuthority)))
                    return false;
                ca = bundle;
                return true;
            }
            finally { foreach (var cert in certs) cert.Dispose(); }
        }
        catch (SafeError) { return false; }
        catch (System.Security.Cryptography.CryptographicException) { return false; }
    }

    internal static SocketsHttpHandler Handler(string? ca)
    {
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false };
        if (ca != null)
        {
            var policy = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                RevocationMode = handler.SslOptions.CertificateRevocationCheckMode
            };
            policy.CustomTrustStore.ImportFromPem(ca);
            handler.SslOptions.CertificateChainPolicy = policy;
        }
        // Preserve the platform verdict. Convert only failed checks into operator guidance.
        handler.SslOptions.RemoteCertificateValidationCallback = (_, _, chain, errors) =>
        {
            if (errors == SslPolicyErrors.None) return true;
            if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
                throw new Problem("TLS hostname mismatch. Use a provider hostname listed on its certificate.");
            if (chain?.ChainStatus.Any(s => s.Status.HasFlag(X509ChainStatusFlags.NotTimeValid)) == true)
                throw new Problem("TLS certificate expired or not yet valid. Check the provider certificate, CA dates and system clock.");
            throw new Problem("TLS certificate chain failed verification. Check the issuing CA, intermediate certificates and any TLS proxy.");
        };
        return handler;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri?.Scheme != "https")
            throw new Problem("The provider must advertise HTTPS endpoints. Check its public URL and reverse proxy.");
        var response = await base.SendAsync(request, ct);
        if (response.IsSuccessStatusCode) return response;
        var status = (int)response.StatusCode;
        using var rejected = response;
        var post = request.Method == HttpMethod.Post;
        var stage = post ? "" : request.RequestUri.AbsolutePath.EndsWith("/.well-known/openid-configuration", StringComparison.Ordinal)
            ? "Discovery " : "Signing keys ";
        var detail = post && status is >= 400 and < 500 ? await OAuthError(response.Content, response.StatusCode, ct) : null;
        var guidance = detail ?? (status switch
        {
            >= 300 and < 400 => "The provider redirected a backchannel request. Configure its final HTTPS issuer and endpoints.",
            407 or 502 or 504 => "A proxy or gateway rejected the request. Check proxy access and routing to the provider.",
            429 => "The provider rate limit was reached. Retry later.",
            >= 500 => "The provider returned a server error. Check its availability and logs.",
            _ when post => "Check proxy access logs and provider routing, then verify client credentials and the exact redirect URI.",
            _ => "The provider rejected a metadata request. Check the realm issuer URL and public access to discovery and signing keys."
        });
        throw new Problem($"{stage}HTTP {status}. {guidance}", post);
    }

    // Only fixed messages can reach the logs. A proxy may return HTML or echo request data.
    internal static async Task<string?> OAuthError(HttpContent content, System.Net.HttpStatusCode status, CancellationToken ct)
    {
        if (content.Headers.ContentType?.MediaType != "application/json") return null;
        try
        {
            await content.LoadIntoBufferAsync(8192, ct);
            using var json = JsonDocument.Parse(await content.ReadAsByteArrayAsync(ct));
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.String)
                return null;
            return error.GetString() switch
            {
                "invalid_client" => "invalid_client. Verify the client ID, secret and client authentication method in this realm.",
                "unauthorized_client" => "unauthorized_client. Check client permissions and authorization code flow.",
                "invalid_request" when status == System.Net.HttpStatusCode.Unauthorized =>
                    "invalid_request. Check client authentication first. Verify the issuer realm, client ID, current secret and client authentication method.",
                "invalid_request" => "invalid_request. Check the exact redirect URI, PKCE S256 and provider request policy.",
                "invalid_grant" => "invalid_grant. Restart sign-in and verify the redirect URI and clock.",
                "invalid_scope" => "invalid_scope. Verify the client can request openid.",
                "access_denied" => "access_denied. Check provider access policies.",
                _ => null
            };
        }
        catch (Exception e) when (e is JsonException or HttpRequestException or IOException or OperationCanceledException)
        {
            return null;
        }
    }

    // IdentityModel wraps transport exceptions. Never copy exception messages, provider
    // response bodies, endpoint URLs or token claims into diagnostics.
    internal static string Explain(Exception? error, bool callback = false)
    {
        for (var e = error; e != null; e = e.InnerException)
        {
            if (e is Problem problem) return problem.Describe(callback);
            if (e is OperationCanceledException or TimeoutException)
                return "The provider request timed out. Check network routing, firewalls and provider availability.";
            if (e is HttpRequestException http)
                return http.HttpRequestError switch
                {
                    HttpRequestError.NameResolutionError => "DNS lookup failed. Check that the manager host or container can resolve the provider hostname.",
                    HttpRequestError.ProxyTunnelError => "The HTTPS proxy tunnel failed. Check proxy settings and provider access.",
                    HttpRequestError.SecureConnectionError when http.GetBaseException() is Problem tls => tls.Describe(callback),
                    HttpRequestError.SecureConnectionError => "TLS negotiation failed. Check provider HTTPS support and certificate trust.",
                    _ => "Could not reach the provider. Check its port, firewall and network route from the manager."
                };
            if (e is SecurityTokenExpiredException or SecurityTokenNotYetValidException)
                return "The ID token is outside its valid time window. Check clock synchronization.";
            if (e is SecurityTokenInvalidIssuerException or SecurityTokenInvalidAudienceException)
                return "The ID token issuer or audience does not match. Check the realm issuer and client ID.";
            if (e is SecurityTokenException)
                return "ID token validation failed. Check provider signing keys, token claims and clock synchronization.";
            if (e is OpenIdConnectProtocolException)
                return "The OIDC exchange failed. Check client credentials, authorization code flow, PKCE and the registered callback.";
        }
        return callback
            ? "The sign-in callback failed. Check the registered redirect URI, proxy headers, cookies and session lifetime."
            : "Provider discovery failed. Check the issuer, metadata and signing keys with Test SSO connection.";
    }

    internal static async Task<IResult> Test(HttpContext context, Sessions sessions, IAntiforgery csrf, OperationLog log)
    {
        if (!sessions.Valid(context.User) || !await csrf.IsRequestValidAsync(context)) return Results.BadRequest();
        var form = await context.Request.ReadFormAsync();
        var issuer = form["issuer"].ToString().Trim();
        IResult Finish(bool ok, string message)
        {
            var reference = log.Write(ok ? LogLevel.Information : LogLevel.Error, "SSO",
                "Connection test. " + message, context.TraceIdentifier);
            var recorded = !ok || log.Policy.Minimum <= LogLevel.Information || log.DebugUntil != null;
            return Results.Json(new { ok, message, reference = recorded ? reference : null });
        }
        if (!ValidIssuer(issuer)) return Finish(false, "Enter the exact HTTPS issuer without a query or fragment.");
        if (!TryCa(form["ca"].ToString(), out var ca)) return Finish(false, InvalidCa);

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            timeout.CancelAfter(Timeout);
            using var client = new HttpClient(new SsoConnection(ca)) { MaxResponseContentBufferSize = 1024 * 1024 };
            log.Write(LogLevel.Debug, "SSO", "Requesting provider discovery metadata.", context.TraceIdentifier);
            var metadata = await client.GetStringAsync(issuer.TrimEnd('/') + "/.well-known/openid-configuration", timeout.Token);
            var config = OpenIdConnectConfiguration.Create(metadata);
            if (config.Issuer != issuer)
                return Finish(false, "The advertised issuer differs from the entered URL. Check the realm, public hostname and trailing slash.");
            if (!Https(config.AuthorizationEndpoint) || !Https(config.TokenEndpoint) || !Https(config.JwksUri))
                return Finish(false, "Discovery must advertise HTTPS authorization, token and signing key endpoints.");
            var par = !string.IsNullOrEmpty(config.PushedAuthorizationRequestEndpoint);
            if (par && !Https(config.PushedAuthorizationRequestEndpoint))
                return Finish(false, "Discovery must advertise an HTTPS pushed authorization request (PAR) endpoint.");
            if (config.ResponseTypesSupported.Count > 0 && !config.ResponseTypesSupported.Contains("code"))
                return Finish(false, "The provider does not advertise authorization code flow.");
            log.Write(LogLevel.Debug, "SSO", "Requesting provider signing keys.", context.TraceIdentifier);
            var keys = new JsonWebKeySet(await client.GetStringAsync(config.JwksUri, timeout.Token));
            if (keys.GetSigningKeys().Count == 0)
                return Finish(false, "No usable signing keys found. Check the provider key set.");
            return Finish(true, "TLS, issuer, discovery and signing keys verified. " +
                (par ? "The provider advertises PAR. Sign-in sends a POST before the browser redirects. " : "") +
                "Sign in separately to check client credentials, redirect and account mapping.");
        }
        catch (Exception ex) when (!context.RequestAborted.IsCancellationRequested)
        {
            return Finish(false, Explain(ex));
        }
    }
}
