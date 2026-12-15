using System.Net;
using System.Security.Cryptography.X509Certificates;

namespace Manager;

internal static partial class AlertWebhook
{
    internal static HttpClient CreateClient(X509Certificate2? certificate = null, SocketsHttpHandler? handler = null)
    {
        handler ??= new();
        handler.AllowAutoRedirect = false;
        handler.UseCookies = false;
        handler.PooledConnectionLifetime = TimeSpan.FromMinutes(5);
        if (certificate != null) handler.SslOptions.ClientCertificates = new X509CertificateCollection { certificate };
        return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
    }

    private static async Task<HttpStatusCode> Send(HttpClient shared, WebhookDestination destination, AlertMessage message,
        string format, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Validate(destination.Url));
        request.Headers.Add("Idempotency-Key", message.Id);
        request.Content = message.Content(format);
        var credentials = destination.Credentials;
        // Sign exactly the bytes sent. A retry has a new timestamp but keeps its event ID.
        var body = await request.Content.ReadAsByteArrayAsync(ct);
        credentials.Apply(request, body, DateTimeOffset.UtcNow);
        // A TLS identity belongs to the connection. Never pool it with other destinations or revisions.
        using var certificate = credentials.Mode == "MutualTls" ? credentials.ClientCertificate() : null;
        using var isolated = certificate == null ? null : CreateClient(certificate);
        using var response = await (isolated ?? shared).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        return response.StatusCode;
    }

    internal static async Task<string> Test(HttpClient client, WebhookDestination destination, string format, CancellationToken ct,
        OperationLog? log = null)
    {
        var message = new AlertMessage($"test-{Guid.NewGuid():N}", "webhook-test", "test", "test", DateTimeOffset.UtcNow);
        var reference = log?.Write(LogLevel.Debug, "Notifications", "Sending webhook test.");
        SafeError Failure(string advice)
        {
            if (log == null) return new(advice);
            log.Write(LogLevel.Warning, "Notifications", advice, reference);
            return new($"{advice} Reference {reference}.");
        }
        HttpStatusCode status;
        try { status = await Send(client, destination, message, format, ct); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw Failure("Webhook test timed out after eight seconds. Check the receiver before retrying."); }
        catch (HttpRequestException e)
        {
            throw Failure(e.HttpRequestError switch
            {
                HttpRequestError.SecureConnectionError => "TLS failed. Check the server name, trusted CA and client certificate requirements.",
                HttpRequestError.NameResolutionError => "Could not resolve the webhook host. Check DNS.",
                HttpRequestError.ProxyTunnelError => "The HTTPS proxy tunnel failed. Check proxy access.",
                _ => "Could not reach the webhook. Check the HTTPS endpoint and network access."
            });
        }
        if ((int)status is >= 200 and < 300)
        {
            var accepted = $"Webhook test accepted (HTTP {(int)status}). No settings changed.";
            log?.Write(LogLevel.Information, "Notifications", accepted, reference);
            return accepted;
        }
        throw Failure($"Webhook test failed (HTTP {(int)status}). {Advice(status)}");
    }

    private static string Advice(HttpStatusCode status) => status switch
    {
        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "Check authentication and permissions.",
        HttpStatusCode.TooManyRequests => "The receiver is rate limiting requests.",
        _ when (int)status is >= 200 and < 300 => "",
        _ when (int)status is >= 300 and < 400 => "Redirects are disabled. Enter the final HTTPS URL.",
        _ when (int)status >= 500 => "Check receiver availability.",
        _ => "Check the URL, message format and receiver logs."
    };
}
