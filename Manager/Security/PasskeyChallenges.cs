using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;

namespace Manager;

public sealed class PasskeyOrigin
{
    private readonly Uri? configured;
    public string Domain => configured?.IdnHost ?? "localhost";

    public PasskeyOrigin()
    {
        var value = Environment.GetEnvironmentVariable("TALOS_MANAGER_PUBLIC_ORIGIN");
        if (string.IsNullOrEmpty(value)) value = Environment.GetEnvironmentVariable("TALOS_MANAGER_PASSKEY_ORIGIN");
        if (string.IsNullOrEmpty(value)) return;
        if (!Uri.TryCreate(value, UriKind.Absolute, out configured) || configured.Scheme != "https" ||
            configured.HostNameType != UriHostNameType.Dns || configured.UserInfo != "" ||
            configured.PathAndQuery != "/" || configured.Fragment != "")
            throw new InvalidOperationException("The manager origin must be an HTTPS DNS origin without a path.");
    }

    public bool Allows(HttpRequest request) =>
        configured == null
            ? request.Host.Host == "localhost" &&
              (request.Host.Port ?? (request.IsHttps ? 443 : 80)) == request.HttpContext.Connection.LocalPort
            :
            $"{request.Scheme}://{request.Host}" == configured.GetLeftPart(UriPartial.Authority);

    public bool Matches(HttpRequest request, string? origin) =>
        Allows(request) && origin == $"{request.Scheme}://{request.Host}";
}

internal record PasskeyChallenge(string State, string Origin, string? Session, string? Label, DateTimeOffset Expires);

internal sealed class PasskeyChallenges
{
    private readonly ConcurrentDictionary<string, PasskeyChallenge> active = new();
    private const string Cookie = "TalosPasskey";
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);

    public void Issue(HttpContext context, string state, string? label = null)
    {
        var now = DateTimeOffset.UtcNow;
        foreach (var item in active)
            if (item.Value.Expires <= now) active.TryRemove(item.Key, out _);

        var ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var origin = context.Request.Headers.Origin.ToString();
        active[ticket] = new(state, origin, context.User.FindFirstValue("session"), label, now + Lifetime);
        context.Response.Cookies.Append(Cookie, ticket, new CookieOptions
        {
            HttpOnly = true,
            Secure = context.Request.IsHttps,
            SameSite = SameSiteMode.Strict,
            MaxAge = Lifetime,
            Path = "/passkeys"
        });
    }

    public PasskeyChallenge? Consume(HttpContext context, bool register)
    {
        string? ticket = context.Request.Cookies[Cookie];
        context.Response.Cookies.Delete(Cookie, new CookieOptions { Path = "/passkeys", Secure = context.Request.IsHttps });
        if (ticket == null || !active.TryRemove(ticket, out var challenge) ||
            challenge.Expires <= DateTimeOffset.UtcNow || register != (challenge.Label != null) ||
            challenge.Session != context.User.FindFirstValue("session") ||
            challenge.Origin != context.Request.Headers.Origin.ToString()) return null;
        return challenge;
    }
}
