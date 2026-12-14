using Manager;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

static class WebhookTlsChecks
{
    private const string Receiver = "receiver.example.invalid";

    internal static async Task Run()
    {
        using var signingKey = RSA.Create(2048);
        var ca = Request("Webhook test CA", signingKey);
        ca.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        ca.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        var now = DateTimeOffset.UtcNow;
        using var root = ca.CreateSelfSigned(now.AddDays(-7), now.AddDays(7));

        using var serverKey = RSA.Create(2048);
        using var clientKey = RSA.Create(2048);
        using var server = Issue(root, serverKey, now, server: true);
        using var identity = Issue(root, clientKey, now, server: false);
        using var expired = Issue(root, clientKey, now.AddDays(-3), server: false);
        var pem = identity.ExportCertificatePem();
        var key = clientKey.ExportPkcs8PrivateKeyPem();
        Reject("invalid certificate", key);
        Reject(pem, serverKey.ExportPkcs8PrivateKeyPem());
        Reject(expired.ExportCertificatePem(), key);
        Reject(server.ExportCertificatePem(), serverKey.ExportPkcs8PrivateKeyPem());

        using var certificate = Credentials(pem, key).ClientCertificate();
        if (!certificate.HasPrivateKey || !identity.Equals(certificate))
            throw new Exception("The webhook client loaded the wrong identity.");

        await Exchange(root, server, certificate, trustServer: true);
        await Exchange(root, server, certificate, trustServer: false);
        Console.WriteLine("PASS webhook mTLS identity, certificate rejection, server trust and redirect isolation");
    }

    private static CertificateRequest Request(string name, RSA key) =>
        new("CN=" + name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

    private static X509Certificate2 Issue(X509Certificate2 root, RSA key, DateTimeOffset now, bool server)
    {
        var request = Request(server ? Receiver : "Webhook test sender", key);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        var usage = new OidCollection { new Oid(server ? "1.3.6.1.5.5.7.3.1" : "1.3.6.1.5.5.7.3.2") };
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(usage, true));
        if (server)
        {
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName(Receiver);
            request.CertificateExtensions.Add(names.Build());
        }
        using var cert = request.Create(root, now.AddDays(-1), now.AddDays(1), RandomNumberGenerator.GetBytes(16));
        return cert.CopyWithPrivateKey(key);
    }

    private static WebhookCredentials Credentials(string certificate, string key) =>
        new() { Mode = "MutualTls", Certificate = certificate, Secret = key };

    private static void Reject(string certificate, string key)
    {
        try { using var unexpected = Credentials(certificate, key).ClientCertificate(); }
        catch (SafeError) { return; }
        throw new Exception("Invalid webhook TLS credentials accepted.");
    }

    private static X509ChainPolicy Trust(X509Certificate2? root)
    {
        var policy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck,
            DisableCertificateDownloads = true
        };
        if (root != null) policy.CustomTrustStore.Add(root);
        return policy;
    }

    private static async Task Exchange(X509Certificate2 root, X509Certificate2 server, X509Certificate2 identity, bool trustServer)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var ct = timeout.Token;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start(1);
        var connections = 0;
        using var handler = new SocketsHttpHandler
        {
            UseProxy = false,
            SslOptions = new() { CertificateChainPolicy = Trust(trustServer ? root : null), AllowTlsResume = false },
            ConnectCallback = async (context, token) =>
            {
                if (context.DnsEndPoint.Host != Receiver || Interlocked.Increment(ref connections) != 1)
                    throw new Exception("Unexpected webhook connection or redirect.");
                // Retain the URL and TLS hostname while bypassing DNS and external networking.
                var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                try
                {
                    await socket.ConnectAsync(listener.LocalEndpoint, token);
                    return new NetworkStream(socket, ownsSocket: true);
                }
                catch { socket.Dispose(); throw; }
            }
        };
        using var client = AlertWebhook.CreateClient(identity, handler);
        await Task.WhenAll(Receive(), Send());
        if (connections != 1) throw new Exception("Expected exactly one connection to the local receiver.");

        async Task Send()
        {
            using var content = new ByteArrayContent("{}"u8.ToArray());
            try
            {
                using var response = await client.PostAsync($"https://{Receiver}/alerts", content, ct);
                if (!trustServer) throw new Exception("Webhook accepted an untrusted server.");
                if (response.StatusCode != HttpStatusCode.TemporaryRedirect)
                    throw new Exception("The webhook must return the original redirect response.");
            }
            catch (HttpRequestException e) when (!trustServer && e.HttpRequestError == HttpRequestError.SecureConnectionError &&
                e.InnerException is AuthenticationException)
            { }
        }

        async Task Receive()
        {
            using var peer = await listener.AcceptTcpClientAsync(ct);
            await using var tls = new SslStream(peer.GetStream());
            try
            {
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificate = server,
                    ClientCertificateRequired = true,
                    CertificateChainPolicy = Trust(root),
                    AllowTlsResume = false
                }, ct);
                // Some TLS stacks finish the server handshake before the client checks trust.
                if (!trustServer)
                {
                    if (await tls.ReadAsync(new byte[1], ct) != 0)
                        throw new Exception("Untrusted receiver received application data.");
                    return;
                }
            }
            catch (Exception e) when (!trustServer && e is AuthenticationException or IOException) { return; }
            if (!tls.IsMutuallyAuthenticated || !identity.Equals(tls.RemoteCertificate))
                throw new Exception("The receiver did not authenticate the configured webhook certificate.");

            using var reader = new StreamReader(tls, Encoding.ASCII, leaveOpen: true);
            if (await reader.ReadLineAsync(ct) != "POST /alerts HTTP/1.1")
                throw new Exception("Missing webhook POST.");
            while (await reader.ReadLineAsync(ct) is { Length: > 0 }) { }
            var body = new char[2];
            if (await reader.ReadBlockAsync(body.AsMemory(), ct) != 2 || new string(body) != "{}")
                throw new Exception("Incomplete webhook body.");
            await tls.WriteAsync("HTTP/1.1 307 Temporary Redirect\r\nLocation: /redirected\r\nConnection: close\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), ct);
        }
    }
}
