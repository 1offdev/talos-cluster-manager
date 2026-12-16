using System.Net;
using Manager;
using Microsoft.AspNetCore.Http;

internal sealed class DirectoryChecks : HttpMessageHandler
{
    internal const string Tenant = "11111111-1111-4111-8111-111111111111";
    internal const string ObjectId = "22222222-2222-4222-8222-222222222222";
    internal const string Issuer = "https://login.microsoftonline.com/" + Tenant + "/v2.0";
    private bool authorized;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.Method == HttpMethod.Post)
        {
            var form = System.Web.HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
            if (request.RequestUri!.AbsoluteUri != $"https://login.microsoftonline.com/{Tenant}/oauth2/v2.0/token" ||
                form["scope"] != "https://graph.microsoft.com/.default" || form["grant_type"] != "client_credentials" ||
                form["client_secret"] != "fixture") throw new Exception("Incorrect tenant or client credentials request.");
            authorized = true;
            return new(HttpStatusCode.OK) { Content = new StringContent("""{"access_token":"fixture-token"}""") };
        }
        if (!authorized || request.Method != HttpMethod.Get || request.RequestUri!.GetLeftPart(UriPartial.Path) != "https://graph.microsoft.com/v1.0/users" ||
            request.Headers.Authorization?.ToString() != "Bearer fixture-token" ||
            System.Web.HttpUtility.ParseQueryString(request.RequestUri.Query)["$filter"] != "startswith(surname,'O''Neil')")
            throw new Exception("Unexpected directory request.");
        return new(HttpStatusCode.OK)
        {
            Content = JsonContent.Create(new
            {
                value = new[] { new { id = ObjectId, userPrincipalName = "sample@example.invalid", accountEnabled = true } }
            })
        };
    }

    internal static async Task Run()
    {
        var provider = new Provider(Issuer, "signin", "private", "", "", "");
        var form = new FormCollection(new()
        {
            ["kind"] = "entra",
            ["client"] = "33333333-3333-4333-8333-333333333333",
            ["secret"] = "fixture"
        });
        if (DirectorySettings.Create(provider with { Issuer = Issuer.Replace(Tenant, "common") }, form) != null ||
            DirectorySettings.Create(provider with { Secret = "fixture" }, form) != null)
            throw new Exception("Directory accepted an unbound tenant or shared secret.");
        using var http = new HttpClient(new DirectoryChecks());
        var settings = DirectorySettings.Create(provider, form) ?? throw new Exception("Invalid Graph settings.");
        var users = await DirectoryClient.Query(http, settings, "lastName", "O'Neil", default);
        if (users is not [{ Disabled: false, Username: "sample@example.invalid" }] ||
            users[0].Subject != DirectoryClient.ObjectLink(Issuer, Tenant, ObjectId) ||
            DirectoryClient.ObjectLink(Issuer, ObjectId, ObjectId) != null ||
            DirectoryClient.ObjectLink("https://example.invalid", Tenant, ObjectId) != null ||
            DirectoryClient.ObjectLink(Issuer, Tenant, "invalid") != null)
            throw new Exception("Entra identity must match the issuer and tenant.");
        Console.WriteLine("PASS Graph application credentials, filter escaping, immutable IDs and tenant isolation");
    }
}
