using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace Manager;

internal static class ReverseProxy
{
    internal static ForwardedHeadersOptions Options(string proxies)
    {
        // Require the proxy to preserve Host. Never accept X-Forwarded-Host or
        // change the peer IP using an arbitrary chain of X-Forwarded-For values.
        var options = new ForwardedHeadersOptions
        {
            ForwardedHeaders = ForwardedHeaders.XForwardedProto,
            ForwardLimit = 1
        };
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        foreach (var peer in proxies.Split(',', StringSplitOptions.TrimEntries))
        {
            if (IPAddress.TryParse(peer, out var address) && address.ToString().Equals(peer, StringComparison.OrdinalIgnoreCase))
                options.KnownProxies.Add(address);
            else if (System.Net.IPNetwork.TryParse(peer, out var network) && network.PrefixLength > 0)
                options.KnownIPNetworks.Add(network);
            else
                throw new InvalidOperationException("TALOS_MANAGER_TRUSTED_PROXIES requires comma-separated proxy IPs or dedicated network CIDRs. Wildcards are forbidden.");
        }
        return options;
    }

    // Diagnostic only. Forwarded Headers Middleware remains the authority for scheme changes.
    private static string Rejection(HttpContext context, ForwardedHeadersOptions options, PasskeyOrigin expected)
    {
        if (!context.Request.IsHttps)
        {
            var peer = context.Connection.RemoteIpAddress;
            bool Listed(IPAddress address) => options.KnownProxies.Contains(address) ||
                options.KnownIPNetworks.Any(network => network.Contains(address));
            if (peer != null && !Listed(peer) && !(peer.IsIPv4MappedToIPv6 && Listed(peer.MapToIPv4())))
            {
                var family = peer.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 && !peer.IsIPv4MappedToIPv6
                    ? "IPv6" : "IPv4";
                return $"Untrusted {family} proxy connection. Check TALOS_MANAGER_TRUSTED_PROXIES for the proxy’s exact addresses on the shared network. Check both IPv4 and IPv6.";
            }
            return "HTTPS was not forwarded. Check that the TLS proxy overwrites X-Forwarded-Proto with https.";
        }
        return !expected.Allows(context.Request)
            ? "The forwarded Host or port does not match TALOS_MANAGER_PUBLIC_ORIGIN. Preserve the browser’s public Host header."
            : "The WebSocket Origin does not match TALOS_MANAGER_PUBLIC_ORIGIN.";
    }

    internal static void UseManagerProxy(this WebApplication app)
    {
        var proxies = Environment.GetEnvironmentVariable("TALOS_MANAGER_TRUSTED_PROXIES");
        var origin = Environment.GetEnvironmentVariable("TALOS_MANAGER_PUBLIC_ORIGIN");
        if (string.IsNullOrEmpty(proxies) && string.IsNullOrEmpty(origin)) return;
        if (string.IsNullOrWhiteSpace(proxies) || string.IsNullOrWhiteSpace(origin))
            throw new InvalidOperationException("Set both TALOS_MANAGER_PUBLIC_ORIGIN and TALOS_MANAGER_TRUSTED_PROXIES for HTTPS proxy mode.");
        if (app.Configuration.GetValue<bool>("FORWARDEDHEADERS_ENABLED"))
            throw new InvalidOperationException("Disable ASPNETCORE_FORWARDEDHEADERS_ENABLED. Configure only the manager's trusted proxies.");

        var expected = app.Services.GetRequiredService<PasskeyOrigin>();
        var options = Options(proxies);
        app.UseForwardedHeaders(options);
        app.Use(async (context, next) =>
        {
            var request = context.Request;
            // Traefik forwards secure WebSocket upgrades as wss. Normalize only
            // the scheme applied by trusted Forwarded Headers Middleware.
            var socket = string.Equals(request.Headers.Upgrade, "websocket", StringComparison.OrdinalIgnoreCase);
            if (socket && request.Scheme == "wss") request.IsHttps = true;

            // The image's loopback health check contains no authentication data.
            if (request.Path != "/healthz" && (!request.IsHttps || !expected.Allows(request) ||
                socket && !expected.Matches(request, request.Headers.Origin)))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                context.Response.Headers.CacheControl = "no-store";
                context.Response.ContentType = "text/plain; charset=utf-8";
                var reason = Rejection(context, options, expected);
                context.Items[typeof(ReverseProxy)] = reason;
                await context.Response.WriteAsync($"Use the configured HTTPS address. {reason} Reference {context.TraceIdentifier}.");
                return;
            }
            await next();
        });
    }
}
