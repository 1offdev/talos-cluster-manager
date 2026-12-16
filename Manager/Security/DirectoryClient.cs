using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Manager;

internal sealed record DirectorySettings(string Kind, string Endpoint, string Client, string Secret, string Mapping, string Revision)
{
    public override string ToString() => "Directory settings (redacted)";

    public static DirectorySettings? Create(Provider provider, IFormCollection form)
    {
        var kind = form["kind"].ToString();
        var endpoint = form["endpoint"].ToString().Trim().TrimEnd('/');
        var client = form["client"].ToString().Trim();
        var mapping = form["mapping"].ToString();
        var secret = form["secret"].ToString();
        if (secret.Length is 0 or > 4096 || secret.Any(char.IsControl) || string.IsNullOrWhiteSpace(secret) ||
            secret == provider.Secret) return null;
        if (kind == "keycloak")
        {
            endpoint = provider.Issuer.TrimEnd('/');
            if (!Regex.IsMatch(new Uri(endpoint).AbsolutePath, @"/realms/[A-Za-z0-9._~-]+\z") ||
                client.Length is 0 or > 512 || client.Any(char.IsControl) || client == provider.Client) return null;
            mapping = "id";
        }
        else if (kind == "entra")
        {
            if (DirectoryClient.Tenant(provider.Issuer) is not { } tenant ||
                !Guid.TryParseExact(client, "D", out _) || client.Equals(provider.Client, StringComparison.OrdinalIgnoreCase)) return null;
            endpoint = "https://login.microsoftonline.com/" + tenant;
            mapping = "oid";
        }
        else if (kind == "scim")
        {
            if (!SsoConnection.ValidIssuer(endpoint) || secret.Any(char.IsWhiteSpace) ||
                mapping is not ("id" or "externalId")) return null;
            client = "";
        }
        else return null;
        return new(kind, endpoint, client, secret, mapping, Guid.NewGuid().ToString("N"));
    }
}

internal sealed record DirectoryUser(string Username, string Name, string Email, string Subject, bool Disabled);

internal static class DirectoryClient
{
    internal const int Limit = 20;

    public const string ObjectPrefix = "entra-oid:";

    public static string? Tenant(string issuer)
    {
        const string prefix = "https://login.microsoftonline.com/";
        return issuer.StartsWith(prefix, StringComparison.Ordinal) && issuer.EndsWith("/v2.0", StringComparison.Ordinal) &&
            issuer.Length == prefix.Length + 41 && Guid.TryParseExact(issuer[prefix.Length..^5], "D", out var tenant)
            ? tenant.ToString("D") : null;
    }

    public static string? ObjectLink(string issuer, string? tid, string? oid) =>
        Tenant(issuer) is { } tenant && tenant.Equals(tid, StringComparison.OrdinalIgnoreCase) &&
        Guid.TryParseExact(oid, "D", out var id) ? ObjectPrefix + id.ToString("D") : null;

    public static async Task<DirectoryUser[]> Find(DirectorySettings settings, string? ca, string field, string term, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var http = new HttpClient(SsoConnection.Handler(ca)) { MaxResponseContentBufferSize = 1024 * 1024 };
        return await Query(http, settings, field, term, timeout.Token);
    }

    internal static async Task<DirectoryUser[]> Query(HttpClient http, DirectorySettings settings, string field, string term, CancellationToken ct)
    {
        var token = settings.Secret;
        string url;
        var keycloak = settings.Kind == "keycloak";
        var entra = settings.Kind == "entra";
        if (keycloak || entra)
        {
            var fields = new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = settings.Client,
                ["client_secret"] = settings.Secret
            };
            if (entra) fields["scope"] = "https://graph.microsoft.com/.default";
            using var form = new FormUrlEncodedContent(fields);
            var path = entra ? "/oauth2/v2.0/token" : "/protocol/openid-connect/token";
            using var auth = await http.PostAsync(settings.Endpoint + path, form, ct);
            if (!auth.IsSuccessStatusCode) throw new SafeError("Check the directory client, its secret and application permissions.");
            using var body = await Parse(auth, ct);
            token = Value(body.RootElement, "access_token");
        }
        if (entra)
        {
            var property = field switch
            {
                "username" => "userPrincipalName",
                "email" => "mail",
                "firstName" => "givenName",
                "lastName" => "surname",
                _ => throw new SafeError("Unknown search field.")
            };
            var filter = $"startswith({property},'{term.Replace("'", "''")}')";
            url = $"https://graph.microsoft.com/v1.0/users?$top={Limit + 1}&$select=id,displayName,mail,userPrincipalName,accountEnabled&$filter=" +
                Uri.EscapeDataString(filter);
        }
        else if (keycloak)
        {
            var realm = settings.Endpoint.LastIndexOf("/realms/", StringComparison.Ordinal);
            url = settings.Endpoint.Insert(realm, "/admin") + "/users?briefRepresentation=true&max=" + (Limit + 1) +
                "&" + field + "=" + Uri.EscapeDataString(term);
        }
        else
        {
            var attribute = field switch
            {
                "username" => "userName",
                "email" => "emails.value",
                "firstName" => "name.givenName",
                "lastName" => "name.familyName",
                _ => throw new SafeError("Unknown search field.")
            };
            var filter = attribute + " sw " + JsonSerializer.Serialize(term);
            url = settings.Endpoint + "/Users?startIndex=1&count=" + (Limit + 1) + "&filter=" + Uri.EscapeDataString(filter);
            http.DefaultRequestHeaders.Accept.Add(new("application/scim+json"));
        }
        if (string.IsNullOrWhiteSpace(token) || token.Any(char.IsControl))
            throw new SafeError("The directory did not return a usable access token.");
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var response = await http.GetAsync(url, ct);
        if (!response.IsSuccessStatusCode)
            throw new SafeError(response.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "Directory access denied. Check read permissions and credentials.",
                HttpStatusCode.BadRequest when settings.Kind == "scim" => "The SCIM directory rejected this filter. Check support for starts-with searches.",
                _ => $"Directory returned HTTP {(int)response.StatusCode}. Verify the directory endpoint and read permissions."
            });
        using var json = await Parse(response, ct);
        var list = json.RootElement;
        if (entra)
        {
            if (list.ValueKind != JsonValueKind.Object || !list.TryGetProperty("value", out var users))
                throw new SafeError("Invalid Microsoft Graph response.");
            list = users;
        }
        else if (!keycloak)
        {
            if (list.ValueKind != JsonValueKind.Object) throw new SafeError("Expected a SCIM list response.");
            if (!list.TryGetProperty("Resources", out var resources))
            {
                if (list.TryGetProperty("totalResults", out var count) && count.ToString() == "0") return [];
                throw new SafeError("SCIM response is missing Resources.");
            }
            list = resources;
        }
        if (list.ValueKind != JsonValueKind.Array) throw new SafeError("Invalid directory response.");
        return list.EnumerateArray().Take(Limit + 1).Select(item => Read(item, keycloak, settings.Mapping)).ToArray();
    }

    private static async Task<JsonDocument> Parse(HttpResponseMessage response, CancellationToken ct) =>
        JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(ct));

    private static string Value(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString()! : "";

    private static DirectoryUser Read(JsonElement item, bool keycloak, string mapping)
    {
        if (item.ValueKind != JsonValueKind.Object) throw new SafeError("Invalid directory entry.");
        if (mapping == "oid")
        {
            var id = Guid.TryParseExact(Value(item, "id"), "D", out var oid) ? ObjectPrefix + oid.ToString("D") : "";
            return new(Value(item, "userPrincipalName"), Value(item, "displayName"), Value(item, "mail"), id,
                !item.TryGetProperty("accountEnabled", out var enabled) || enabled.ValueKind != JsonValueKind.True);
        }
        var subject = Value(item, mapping);
        if (subject.Length > 512 || subject.Trim() != subject || subject.Any(char.IsControl)) subject = "";
        var username = Value(item, keycloak ? "username" : "userName");
        var email = Value(item, "email");
        var name = keycloak ? (Value(item, "firstName") + " " + Value(item, "lastName")).Trim() : Value(item, "displayName");
        if (!keycloak && item.TryGetProperty("emails", out var emails) && emails.ValueKind == JsonValueKind.Array)
            email = emails.EnumerateArray().Select(e => Value(e, "value")).FirstOrDefault() ?? "";
        var disabled = item.TryGetProperty(keycloak ? "enabled" : "active", out var state) && state.ValueKind != JsonValueKind.True;
        return new(username, name, email, subject, disabled);
    }
}
