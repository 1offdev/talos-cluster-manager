using Manager;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

static class TlsChecks
{
    public static async Task Run()
    {
        var options = ReverseProxy.Options("192.0.2.1, 2001:db8::/64");
        if (options.KnownProxies.Count != 1 || options.KnownIPNetworks.Count != 1 || options.ForwardLimit != 1 ||
            options.ForwardedHeaders != Microsoft.AspNetCore.HttpOverrides.ForwardedHeaders.XForwardedProto)
            throw new Exception("Unexpected proxy trust scope.");
        foreach (var invalid in new[] { "", "*", "0.0.0.0/0", "::/0", "proxy.example.org", "192.0.2.1," })
        {
            try { ReverseProxy.Options(invalid); throw new Exception("Unsafe proxy configuration accepted."); }
            catch (InvalidOperationException) { }
        }
        Console.WriteLine("PASS proxy trust boundaries and forwarding limits");

        foreach (var body in new[] { "<html>private</html>", """{"error":"private"}""", """{"error":123}""",
            """{"error":"invalid_client"}""" + new string(' ', 8192) })
        {
            using var rejected = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
            if (await SsoConnection.OAuthError(rejected, System.Net.HttpStatusCode.BadRequest, default) != null)
                throw new Exception("Unexpected provider error content accepted.");
        }
        Console.WriteLine("PASS malformed, unknown and oversized OIDC errors suppressed");

        using var invalidRequest = new StringContent("""{"error":"invalid_request"}""", System.Text.Encoding.UTF8, "application/json");
        var unauthorized = await SsoConnection.OAuthError(invalidRequest, System.Net.HttpStatusCode.Unauthorized, default);
        var badRequest = await SsoConnection.OAuthError(invalidRequest, System.Net.HttpStatusCode.BadRequest, default);
        if (unauthorized?.Contains("client authentication first") != true || badRequest?.Contains("redirect URI") != true)
            throw new Exception("OIDC guidance did not distinguish client authentication from request validation.");
        Console.WriteLine("PASS OIDC invalid_request guidance for HTTP 401 and 400");

        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=Test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-2), DateTimeOffset.UtcNow.AddDays(1));
        var pem = cert.ExportCertificatePem();
        var bundle = VCenterTls.Normalize("\uFEFF" + pem.ReplaceLineEndings("\r\n") + "\r\n" + pem);
        if (bundle != pem + "\n" + pem + "\n") throw new Exception("PEM bundle normalization failed");
        foreach (var invalid in new[] { "garbage", pem + "\n-----BEGIN PRIVATE KEY-----", pem + "\n-----BEGIN CERTIFICATE-----\nAA==\n-----END CERTIFICATE-----" })
        {
            try { VCenterTls.Normalize(invalid); throw new Exception("Invalid bundle accepted"); }
            catch (SafeError e) when (e.Message.StartsWith("Invalid trusted CA")) { }
        }
        foreach (var (error, expected) in new[]{
            ("x509: certificate signed by unknown authority","chain"),
            ("x509: certificate is valid for test, not other","hostname"),
            ("x509: cannot validate certificate for 192.0.2.1 because it doesn't contain any IP SANs","IP mismatch"),
            ("x509: certificate has expired or is not yet valid","expired"),
            ("proxyconnect tcp: connection refused","Proxy"),
            ("502 Bad Gateway","gateway"),
            ("dial tcp: no route to host","route"),
            ("connection refused","refused"),
            ("lookup test: no such host","DNS"),
            ("unexpected EOF","closed")})
        {
            var message = VCenterTls.Explain(error + " sensitive-value");
            if (message == null || !message.Contains(expected) || message.Contains("sensitive-value"))
                throw new Exception("Incorrect error translation for " + expected);
        }
        var original = Environment.GetEnvironmentVariable("NO_PROXY");
        var tools = new Capture();
        var url = new Uri("https://192.0.2.1:8443/");
        var env = new Dictionary<string, string>();
        VCenterTls.UseOriginCertificate(env, url);
        if (!env["NO_PROXY"].EndsWith("192.0.2.1:8443") || env["NO_PROXY"] != env["no_proxy"]) throw new Exception("Incorrect proxy scope");
        var client = new Govc(tools, new(url.ToString(), "test", "sensitive-value", bundle), default);
        try { await client.Run(["about"]); throw new Exception("Failed command accepted"); }
        catch (SafeError e) when (e.Message.Contains("chain") && !e.Message.Contains("sensitive-value")) { }
        if (tools.Contents != bundle || File.Exists(tools.Path) || Environment.GetEnvironmentVariable("NO_PROXY") != original)
            throw new Exception("CA file lifetime or proxy isolation failed");
        Console.WriteLine("PASS CA parsing, scoped govc trust, cleanup, TLS and transport diagnoses");
    }

    sealed class Capture : ITools
    {
        public string? Path, Contents;
        public Task<Result> Run(string tool, string[] args, CancellationToken ct, Dictionary<string, string>? env = null, string? cwd = null, int seconds = 120, string? input = null)
        {
            Path = env!["GOVC_TLS_CA_CERTS"];
            Contents = File.ReadAllText(Path);
            if (env["GOVC_INSECURE"] != "false" || args.Contains("-k") ||
                (VCenterTls.SandboxProxy() != null && !env["NO_PROXY"].EndsWith("192.0.2.1:8443")))
                throw new Exception("Unexpected govc environment");
            return Task.FromResult(new Result(1, "", "x509: certificate signed by unknown authority sensitive-value"));
        }
    }
}
