using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Manager;

internal static class LogEndpoints
{
    internal static void UseOperationLog(this WebApplication app, OperationLog log)
    {
        app.Lifetime.ApplicationStarted.Register(() => log.Write(LogLevel.Information, "Manager",
            $"Manager {ReleaseSource.ManagerBuild} started. " + (Toolchain.Current.Ready ? "CLI checks passed." : "CLI checks failed. Deployment processing is suspended.")));
        app.Lifetime.ApplicationStopping.Register(() => log.Write(LogLevel.Information, "Manager", "Manager stopping."));
        app.Use(async (context, next) =>
        {
            var id = context.TraceIdentifier = OperationLog.NewReference();
            context.Response.Headers["X-Request-ID"] = id;
            try
            {
                await next(context);
                var status = context.Response.StatusCode;
                if (status == 400 && context.Items[typeof(ReverseProxy)] is string rejection)
                    log.Write(LogLevel.Warning, "HTTP", $"HTTP 400. {rejection}", id);
                else if (context.Request.Path.StartsWithSegments("/passkeys") && status is 400 or 409 or 503)
                {
                    var advice = context.Response.Headers["Passkey-Error"].ToString() switch
                    {
                        "origin" => "Origin mismatch. Check the public address, proxy and browser privacy settings.",
                        "csrf" => "Form token invalid. Reload the page before trying again.",
                        "challenge" => "Challenge expired or replaced. Retry from a single browser tab.",
                        "credential" => "Credential verification failed. Check the registered passkey and hostname.",
                        _ when status == 503 => "Check the protection keys and storage availability.",
                        _ => "Review the browser message, password and passkey provider."
                    };
                    log.Write(LogLevel.Warning, "Passkeys", $"HTTP {status}. {advice}", id);
                }
                else if (status >= 500 || status is 400 or 429)
                {
                    var guidance = status switch
                    {
                        400 => "Check the public origin, forwarded protocol and form token. Reload the page before retrying.",
                        429 => "Request limit reached. Wait a minute before retrying.",
                        _ => "Check service readiness and recent errors."
                    };
                    log.Write(status >= 500 ? LogLevel.Error : LogLevel.Warning, "HTTP", $"HTTP {status}. {guidance}", id);
                }
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
            catch (Exception ex)
            {
                log.Write(LogLevel.Error, "HTTP", "Request failed. " + OperationLog.Reason(ex), id);
                if (context.Response.HasStarted) { context.Abort(); return; }
                context.Response.Clear();
                context.Response.StatusCode = ex is BadHttpRequestException bad ? bad.StatusCode : 500;
                context.Response.Headers.CacheControl = "no-store";
                context.Response.Headers["X-Request-ID"] = id;
                await context.Response.WriteAsync($"Request failed. Give the administrator this reference: {id}");
            }
        });
        app.MapGet("/logs/support", Download).RequireAuthorization(p => p.RequireRole("Administrator"))
            .RequireRateLimiting("account-changes");
    }

    private static async Task<IResult> Download(HttpContext http, Store db, Sessions sessions, OperationLog log)
    {
        if (!sessions.Valid(http.User)) return Results.Forbid();
        await Audit.Write(db, "admin", "Download", "Issued manager log support bundle");
        var data = Bundle(log);
        log.Write(LogLevel.Information, "Manager", "Administrator downloaded the manager support bundle.", http.TraceIdentifier);
        return Results.File(data, "application/zip", "manager-logs.zip");
    }

    internal static byte[] Bundle(OperationLog log)
    {
        var tools = Toolchain.Current;
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            using (var stream = zip.CreateEntry("manager.json").Open())
                JsonSerializer.Serialize(stream, new
                {
                    GeneratedUtc = DateTimeOffset.UtcNow,
                    log.Started,
                    Version = ReleaseSource.ManagerBuild,
                    Runtime = RuntimeInformation.FrameworkDescription,
                    tools.Platform,
                    tools.Ready,
                    Tools = tools.Pins.Select(p => new { p.Name, p.Version, Verified = tools.Verified(p.Name) }),
                    log.Policy,
                    log.DebugUntil,
                    log.DiskError
                }, OperationLog.Json);
            using var events = zip.CreateEntry("events.json").Open();
            JsonSerializer.Serialize(events, log.Snapshot().Entries, OperationLog.Json);
        }
        return buffer.ToArray();
    }
}

// Framework log states and exception strings may contain callback URLs, key identifiers,
// claims and SQL values. Use category groups, numeric event IDs and classified failures only.
internal sealed class SafeLogProvider(OperationLog log) : ILoggerProvider
{
    public void Dispose() { }
    public ILogger CreateLogger(string categoryName) => new Sink(log, categoryName switch
    {
        var name when name.StartsWith("Microsoft.EntityFrameworkCore.", StringComparison.Ordinal) => "Database",
        var name when name.StartsWith("Microsoft.AspNetCore.DataProtection.", StringComparison.Ordinal) => "Protection keys",
        var name when name.StartsWith("Microsoft.AspNetCore.Components.", StringComparison.Ordinal) => "Blazor",
        var name when name.StartsWith("Microsoft.AspNetCore.Server.", StringComparison.Ordinal) => "HTTP",
        _ => "Runtime"
    });

    private sealed class Sink(OperationLog log, string area) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => level >= LogLevel.Warning;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(level)) return;
            var reason = (area, id.Id) switch
            {
                ("Protection keys", 35) => "No key encryptor is configured. Restrict access to the key volume and its backups.",
                ("Blazor", _) => "The interactive session encountered a problem. Reload the page and check the WebSocket connection.",
                ("Database", _) => "Check database availability, free space and data volume permissions.",
                _ => exception != null ? OperationLog.Reason(exception) : "Check service configuration and adjacent log entries."
            };
            log.Write(level, area, $"Framework event {id.Id}. {reason}");
        }
    }
}
