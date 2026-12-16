using Manager;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;

internal sealed class SsoChecks : HttpMessageHandler
{
    const string Issuer = "https://identity.example.invalid";
    private string tokenIssuer = Issuer;
    private bool wrongTenant;
    private readonly RsaSecurityKey key = new(RSA.Create(2048)) { KeyId = "test" };

    public void Configure(IServiceCollection services)
    {
        services.PostConfigure<OpenIdConnectOptions>("oidc", o =>
        {
            // The loopback TLS fixture exercises the real discovery and challenge transport.
            if (Uri.TryCreate(o.Authority, UriKind.Absolute, out var uri) && uri.IsLoopback) return;
            if (o.Authority == DirectoryChecks.Issuer)
            {
                if (!o.Scope.Contains("profile")) throw new Exception("Missing profile scope.");
                tokenIssuer = DirectoryChecks.Issuer;
                wrongTenant = o.ClientSecret == "wrong-tenant";
            }
            o.Backchannel = new HttpClient(this, false);
            var config = new OpenIdConnectConfiguration
            {
                Issuer = tokenIssuer,
                AuthorizationEndpoint = Issuer + "/authorize",
                TokenEndpoint = Issuer + "/token"
            };
            config.SigningKeys.Add(key);
            o.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(config);
            var redirect = o.Events.OnRedirectToIdentityProvider;
            o.Events.OnRedirectToIdentityProvider = async ctx =>
            {
                await redirect(ctx);
                var msg = ctx.ProtocolMessage;
                if (msg.ClientId != "test" || msg.ResponseType != "code" || msg.GetParameter("code_challenge_method") != "S256")
                    throw new Exception("Missing PKCE");
                // Simulate the browser returning via the IdP redirect, retaining the real handler's state.
                msg.IssuerAddress = msg.RedirectUri;
                msg.Code = msg.Nonce;
                return;
            };
        });
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var form = System.Web.HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
        if (request.RequestUri!.AbsoluteUri != Issuer + "/token" || form["client_secret"] is not ("test" or "wrong-tenant") ||
            string.IsNullOrEmpty(form["code_verifier"])) return new(HttpStatusCode.BadRequest);
        var jwt = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = tokenIssuer,
            Audience = "test",
            SigningCredentials = new SigningCredentials(key, SecurityAlgorithms.RsaSha256),
            Claims = new Dictionary<string, object>
            {
                ["sub"] = "approved",
                ["oid"] = DirectoryChecks.ObjectId,
                ["tid"] = wrongTenant ? DirectoryChecks.ObjectId : DirectoryChecks.Tenant,
                ["groups"] = new[] { "example-operators", "example-readers" },
                ["nonce"] = form["code"]!
            }
        });
        var body = JsonSerializer.Serialize(new { id_token = jwt, access_token = "fixture", token_type = "Bearer" });
        return new(HttpStatusCode.OK) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };
    }
}
