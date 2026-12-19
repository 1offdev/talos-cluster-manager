using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Xml.Linq;

namespace Manager;

// govc sso.user.create requires -p in argv. Use the same SSO Admin SOAP
// operation over verified TLS with an in-memory STS assertion instead.
internal static class LocalServiceAccount
{
    private static readonly XNamespace Soap = "http://schemas.xmlsoap.org/soap/envelope/";
    private static readonly XNamespace Sso = "urn:sso";

    internal static async Task Create(Govc vc, Connection admin, string domain, string name, string password, CancellationToken ct)
    {
        var endpoint = new Uri(new Uri(admin.Url), "/sso-adminserver/sdk/" + Uri.EscapeDataString(domain));
        using var handler = new SocketsHttpHandler { AllowAutoRedirect = false };
        if (!string.IsNullOrWhiteSpace(admin.CaPem))
        {
            var policy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust, RevocationMode = handler.SslOptions.CertificateRevocationCheckMode };
            policy.CustomTrustStore.ImportFromPem(VCenterTls.Normalize(admin.CaPem));
            handler.SslOptions.CertificateChainPolicy = policy;
            if (VCenterTls.SandboxProxy() != null) handler.UseProxy = false;
        }
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 1024 * 1024 };
        async Task<XElement> Call(string operation, XElement target, CancellationToken cancel, string header = "", params XElement[] fields)
        {
            var body = new XElement(Soap + "Body", new XElement(Sso + operation, target, fields));
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Headers.Add("SOAPAction", "urn:sso/version2");
            request.Content = new StringContent($"<Envelope xmlns=\"{Soap}\">{header}{body}</Envelope>", Encoding.UTF8, "text/xml");
            using var response = await http.SendAsync(request, cancel);
            if (response.IsSuccessStatusCode &&
                XElement.Parse(await response.Content.ReadAsStringAsync(cancel)).Element(Soap + "Body")?.Element(Sso + (operation + "Response")) is { } result)
                return result;
            throw new SafeError(operation == "CreateLocalPersonUser"
                ? "SSO could not confirm user creation. Check local password policy, name conflicts and SSO administrator rights."
                : "Cannot access the vCenter SSO administration service. Verify the local SSO domain and administrator privileges.");
        }

        // Use one short-lived SDK session for service discovery and the SSO API.
        XNamespace vim = "urn:vim25";
        async Task<XElement> Sdk(string op, XElement target, CancellationToken cancel, params XElement[] fields)
        {
            var envelope = new XElement(Soap + "Envelope", new XElement(Soap + "Body", new XElement(vim + op, target, fields)));
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(endpoint, "/sdk"));
            request.Headers.Add("SOAPAction", "urn:vim25/7.0.0.0");
            request.Content = new StringContent(envelope.ToString(SaveOptions.DisableFormatting), Encoding.UTF8, "text/xml");
            using var response = await http.SendAsync(request, cancel);
            if (!response.IsSuccessStatusCode) throw new SafeError("Cannot establish or close the temporary vCenter SDK session.");
            return XElement.Parse(await response.Content.ReadAsStringAsync(cancel));
        }
        var content = await Sdk("RetrieveServiceContent",
            new XElement(vim + "_this", new XAttribute("type", "ServiceInstance"), "ServiceInstance"), ct);
        var manager = new XElement(vim + "_this", new XAttribute("type", "SessionManager"), content.Descendants(vim + "sessionManager").Single().Value);
        await Sdk("Login", manager, ct, new XElement(vim + "userName", admin.Username), new XElement(vim + "password", admin.Password));
        try
        {
            var service = await Call("SsoAdminServiceInstance",
                new XElement(Sso + "_this", new XAttribute("type", "SsoAdminServiceInstance"), "SsoAdminServiceInstance"), ct);
            XElement Target(string key)
            {
                var value = service.Element(Sso + "returnval")?.Element(Sso + key);
                if (value?.Attribute("type") is not { } type) throw new SafeError("Missing SSO management service reference.");
                return new(Sso + "_this", new XAttribute("type", type.Value), value.Value);
            }
            var session = Target("sessionManager");
            var principals = Target("principalManagementService");
            var assertion = (await vc.Run(["session.login", "-issue"])).Trim();
            if (XElement.Parse(assertion).Name != XName.Get("Assertion", "urn:oasis:names:tc:SAML:2.0:assertion"))
                throw new SafeError("No usable vCenter SSO assertion was issued.");
            // Preserve the signed assertion's original namespace prefixes and whitespace.
            var now = DateTime.UtcNow;
            var header = $"""
            <Header><wsse:Security xmlns:wsse="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-secext-1.0.xsd" xmlns:wsu="http://docs.oasis-open.org/wss/2004/01/oasis-200401-wss-wssecurity-utility-1.0.xsd">
            <wsu:Timestamp wsu:Id="_{Guid.NewGuid()}"><wsu:Created>{now:O}</wsu:Created><wsu:Expires>{now.AddMinutes(1):O}</wsu:Expires></wsu:Timestamp>{assertion}</wsse:Security></Header>
            """;
            await Call("Login", session, ct, header);
            try
            {
                await Call("CreateLocalPersonUser", principals, ct, "", new XElement(Sso + "userName", name),
                    new XElement(Sso + "userDetails"), new XElement(Sso + "password", password));
            }
            finally
            {
                using var logout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                await Call("Logout", session, logout.Token);
            }
        }
        finally
        {
            using var close = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            await Sdk("Logout", manager, close.Token);
        }
    }
}
