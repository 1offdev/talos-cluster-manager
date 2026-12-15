using Manager;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

internal static class WebhookAuthChecks
{
    internal static async Task Run(Store db, Vault vault)
    {
        const string url = "https://alerts.example.invalid/secret-route";
        var secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var saved = await Alerts.Settings(db, default);
        var legacy = vault.Seal("alert-webhook", url);
        if (WebhookDestination.Open(vault, legacy).Url != url) throw new Exception("Old webhook URL could not be opened.");
        var handler = new Receiver(secret);
        using var client = new HttpClient(handler);
        WebhookCredentials[] options = [
            new() { Mode = "Bearer", Secret = secret },
            new() { Mode = "Basic", User = "test", Secret = secret },
            new() { Mode = "ApiKey", Secret = secret },
            new() { Mode = "Headers", Headers = [new() { Name = "X-Example", Value = secret }, new() { Name = "X-Example-Two", Value = "two" }] },
            new() { Mode = "Hmac", Secret = secret },
            new()
        ];
        foreach (var option in options)
        {
            var rules = new AlertRules();
            await Alerts.Save(db, vault, rules, saved.Revision, url, false, default, option);
            saved = await Alerts.Settings(db, default);
            var inbox = await Alerts.Inbox(db, default, vault);
            var plain = JsonSerializer.Serialize(new { saved, inbox });
            if (plain.Contains(secret) || plain.Contains("secret-route") || inbox.AuthMode != option.Mode)
                throw new Exception("Webhook authentication persisted incorrectly.");
            var keep = new WebhookCredentials { Mode = "Keep" };
            if (WebhookDestination.Resolve(vault, saved, "JSON", "", keep) != saved.Endpoint)
                throw new Exception("Unrelated edit replaced the webhook.");
            ExpectRejection(() => WebhookDestination.Resolve(vault, saved, "Slack", "", keep));
            ExpectRejection(() => WebhookDestination.Resolve(vault, saved, "JSON", url + "/new", keep));
            handler.Expected = option.Mode;
            var destination = WebhookDestination.Open(vault, saved.Endpoint!);
            if (!(await AlertWebhook.Test(client, destination, "JSON", default)).Contains("202"))
                throw new Exception("Test delivery failed.");
            if (await Alerts.Settings(db, default) != saved) throw new Exception("Test persisted settings.");
        }
        var scratch = Directory.CreateTempSubdirectory();
        try
        {
            using var output = new StringWriter();
            var log = new OperationLog(scratch.FullName, writer: output);
            log.Configure(new(), debug: true);
            handler.Expected = "Bearer";
            handler.FailTls = true;
            try
            {
                await AlertWebhook.Test(client, new(url, options[0]), "JSON", default, log);
                throw new Exception("TLS failure was ignored.");
            }
            catch (SafeError error)
            {
                var failure = log.Snapshot().Entries.First();
                if (failure.Area != "Notifications" || !failure.Message.Contains("TLS") || !error.Message.Contains(failure.Reference) ||
                    output.ToString().Contains(secret) || output.ToString().Contains("secret-route") ||
                    error.Message.Contains(secret) || error.Message.Contains("secret-route"))
                    throw new Exception("Webhook test failure diagnostics exposed credentials or lost correlation.");
            }
            handler.Expected = "None";
            handler.FailTls = false;
        }
        finally { scratch.Delete(true); }

        foreach (var status in new[] { HttpStatusCode.Redirect, HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden, HttpStatusCode.BadGateway })
        {
            handler.Status = status;
            try { await AlertWebhook.Test(client, new(url, new()), "JSON", default); }
            catch (SafeError e) when (e.Message.Contains(((int)status).ToString()) && !e.Message.Contains(secret)) { continue; }
            throw new Exception("Unsafe webhook test response.");
        }
        foreach (var name in new[] { "Host", "Authorization", "X-Forwarded-For", "X-Real-IP", "X-Other\r\n" })
            ExpectRejection(() => new WebhookCredentials
            { Mode = "Headers", Headers = [new() { Name = name, Value = "value" }] }.Validate());
        ExpectRejection(() => new WebhookCredentials { Mode = "Bearer", Secret = "bad\r\nvalue" }.Validate());
        ExpectRejection(() => new WebhookCredentials { Mode = "Basic", User = "test:name", Secret = secret }.Validate());
        ExpectRejection(() => new WebhookCredentials
        {
            Mode = "Headers",
            Headers = [
            new() { Name = "X-Key", Value = "one" }, new() { Name = "x-key", Value = "two" }]
        }.Validate());
        await Alerts.Save(db, vault, new(), saved.Revision, "", true, default, new());
        if ((await Alerts.Settings(db, default)).Endpoint != null) throw new Exception("Webhook credentials retained after removal.");
        Console.WriteLine("PASS encrypted webhook auth, destination isolation, HTTP diagnostics, headers and HMAC over exact request bytes");
    }

    private static void ExpectRejection(Action action)
    {
        try { action(); }
        catch (SafeError) { return; }
        throw new Exception("Invalid webhook options accepted.");
    }

    private sealed class Receiver(string secret) : HttpMessageHandler
    {
        internal string Expected = "";
        internal bool FailTls;
        internal HttpStatusCode Status = HttpStatusCode.Accepted;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            string Header(string name) => request.Headers.GetValues(name).Single();
            var body = await request.Content!.ReadAsByteArrayAsync(ct);
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.GetProperty("action").GetString() != "test" ||
                Encoding.UTF8.GetString(body).Contains(secret) || !Header("Idempotency-Key").StartsWith("test-"))
                throw new Exception("Malformed test payload.");
            var authorized = Expected switch
            {
                "Basic" => Header("Authorization") == "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("test:" + secret)),
                "Bearer" => Header("Authorization") == "Bearer " + secret,
                "ApiKey" => Header("X-API-Key") == secret,
                "Headers" => Header("X-Example") == secret && Header("X-Example-Two") == "two",
                "Hmac" => Header("X-Talos-Signature") == "sha256=" + Convert.ToHexStringLower(
                    HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.ASCII.GetBytes(Header("X-Talos-Timestamp") + ".").Concat(body).ToArray())),
                "None" => !request.Headers.Any(h => h.Key.StartsWith("X-") || h.Key == "Authorization"),
                _ => false
            };
            if (!authorized) throw new Exception("Unexpected webhook authentication.");
            if (FailTls) throw new HttpRequestException(HttpRequestError.SecureConnectionError, $"{request.RequestUri} {secret}");
            return new(Status) { Content = new StringContent(secret) };
        }
    }
}
