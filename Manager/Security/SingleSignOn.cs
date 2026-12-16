using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Manager;

internal record Provider(string Issuer, string Client, string Secret, string Subject, string Origin, string Revision, string? Ca = null)
{
    public DirectorySettings? Directory { get; init; }
    public override string ToString() => "OpenID Connect configuration (redacted)";
    public bool Matches(HttpRequest request) => Origin == request.Scheme + "://" + request.Host.Value;
    public bool Allowed(string? issuer, string? subject, string? revision) =>
        issuer == Issuer && Subject.Length > 0 && subject == Subject && revision == Revision;
}

internal sealed class SingleSignOn(Sessions sessions, Vault vault, OperationLog log)
{
    internal volatile Provider? Current;
    internal readonly SemaphoreSlim Gate = new(1);
    public async Task Initialize(Store db)
    {
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE IF NOT EXISTS Sso (Id INTEGER PRIMARY KEY, Protected TEXT NOT NULL)");
        var data = await db.Database.SqlQueryRaw<string>("SELECT Protected AS Value FROM Sso WHERE Id=1").SingleOrDefaultAsync();
        if (data == null) return;
        try
        {
            Current = JsonSerializer.Deserialize<Provider>(vault.Open("oidc", data));
            sessions.Provider = Current?.Revision;
        }
        catch (Exception ex) when (ex is System.Security.Cryptography.CryptographicException or JsonException)
        {
            log.Write(LogLevel.Error, "SSO", "Unable to read saved provider settings. Check protection keys or reconfigure SSO with a local administrator.");
        }
    }

    internal static bool ValidOrigin(string origin) =>
        Uri.TryCreate(origin, UriKind.Absolute, out var url) && url.UserInfo == "" &&
        (url.Scheme == "https" || url.Scheme == "http" && url.IsLoopback) &&
        url.GetLeftPart(UriPartial.Authority) == origin;

    internal static string? UserLink(string? id) =>
        id == "new" || Guid.TryParseExact(id, "N", out _) ? id : null;

    public async Task<IResult> Save(HttpContext context, Store db, IAntiforgery csrf, IPasswordHasher<Admin> hasher,
        IOptionsMonitorCache<OpenIdConnectOptions> cache)
    {
        if (!sessions.Valid(context.User) || !await csrf.IsRequestValidAsync(context)) return Results.BadRequest();
        var form = await context.Request.ReadFormAsync();
        var link = UserLink(form["link"].ToString());
        IResult Return(string status) => Results.Redirect("/security?sso=" + status + (link == null ? "" : "&link=" + link));
        var admin = await db.Admins.SingleAsync();
        var pwd = form["admin-password"].ToString();
        if (pwd.Length is < 14 or > 1024 || hasher.VerifyHashedPassword(admin, admin.Hash, pwd) == PasswordVerificationResult.Failed)
            return Return("password");
        Provider? provider = null;
        if (form["action"] != "disable")
        {
            var issuer = form["issuer"].ToString().Trim();
            var client = form["client"].ToString().Trim();
            var secret = form["secret"].ToString();
            var subject = form["subject"].ToString();
            var origin = form["origin"].ToString().Trim().TrimEnd('/');
            if (!ValidOrigin(origin) || origin != context.Request.Scheme + "://" + context.Request.Host.Value ||
                !SsoConnection.ValidIssuer(issuer) || string.IsNullOrWhiteSpace(secret) ||
                client.Length is 0 or > 512 || subject.Length > 512 || subject != subject.Trim() || subject.Any(char.IsControl) || secret.Length > 4096)
                return Return("invalid");
            if (!SsoConnection.TryCa(form["ca"].ToString(), out var ca))
                return Return("ca");
            provider = new(issuer, client, secret, subject, origin, Guid.NewGuid().ToString("N"), ca);
        }
        await Gate.WaitAsync();
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            if (provider == null) await db.Database.ExecuteSqlRawAsync("DELETE FROM Sso");
            else
            {
                if (await db.Accounts.AnyAsync(a => a.Issuer == provider.Issuer && a.Subject == provider.Subject))
                    return Return("linked");
                if (Current is { } previous && previous.Issuer == provider.Issuer &&
                    previous.Client == provider.Client && previous.Ca == provider.Ca)
                    provider = provider with { Directory = previous.Directory };
                var data = vault.Seal("oidc", JsonSerializer.Serialize(provider));
                await db.Database.ExecuteSqlAsync($"INSERT OR REPLACE INTO Sso (Id,Protected) VALUES (1,{data})");
            }
            await Audit.Write(db, "admin", "Access", provider == null ? "Disabled OpenID Connect" : "Saved OpenID Connect settings");
            await tx.CommitAsync();
            sessions.Provider = provider?.Revision;
            Current = provider;
            cache.TryRemove("oidc");
            log.Write(LogLevel.Information, "SSO", provider == null ? "Provider disabled." : "Provider settings saved.", context.TraceIdentifier);
        }
        finally { Gate.Release(); }
        return Return("saved");
    }
}

internal static class SsoEndpoints
{
    private static void Failure(HttpContext context, OperationLog log, string advice)
    {
        var reference = log.Write(LogLevel.Error, "SSO", advice, context.TraceIdentifier);
        context.Response.Redirect("/login?error=sso&ref=" + reference);
    }

    public static void AddManagerSso(this IServiceCollection services)
    {
        services.AddSingleton<SingleSignOn>();
        services.AddAuthentication().AddOpenIdConnect("oidc", _ => { });
        services.AddOptions<OpenIdConnectOptions>("oidc").Configure<SingleSignOn, Sessions, OperationLog>((o, config, sessions, log) =>
        {
            var provider = config.Current;
            o.ClientId = provider?.Client ?? "disabled";
            o.ClientSecret = provider?.Secret;
            o.Authority = provider?.Issuer ?? "https://disabled.invalid";
            o.CallbackPath = "/signin-oidc";
            // Sessions are local. Only the CSRF-protected logout route ends them.
            o.RemoteSignOutPath = PathString.Empty;
            o.SignedOutCallbackPath = PathString.Empty;
            o.ResponseType = OpenIdConnectResponseType.Code;
            o.ResponseMode = OpenIdConnectResponseMode.Query;
            o.UsePkce = true;
            o.MapInboundClaims = false;
            o.Scope.Clear();
            o.Scope.Add("openid");
            if (provider != null && DirectoryClient.Tenant(provider.Issuer) != null) o.Scope.Add("profile");
            o.SaveTokens = false;
            o.DisableTelemetry = true;
            o.BackchannelHttpHandler = new SsoConnection(provider?.Ca);
            o.BackchannelTimeout = SsoConnection.Timeout;
            o.TokenValidationParameters.ValidateIssuer = true;
            o.TokenValidationParameters.ValidateAudience = true;
            o.TokenValidationParameters.ValidAudience = o.ClientId;
            o.TokenValidationParameters.ValidateLifetime = true;
            if (provider?.Origin.StartsWith("http://") == true)
            {
                o.CorrelationCookie.SecurePolicy = o.NonceCookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
                o.CorrelationCookie.SameSite = o.NonceCookie.SameSite = SameSiteMode.Lax;
            }
            bool Active(HttpRequest request, AuthenticationProperties? props) =>
                provider != null && provider == config.Current && provider.Matches(request) &&
                props != null && props.Items.TryGetValue("revision", out var version) && version == provider.Revision;
            var tokenKey = new object();
            o.Events = new()
            {
                OnRedirectToIdentityProvider = ctx =>
                {
                    if (!Active(ctx.Request, ctx.Properties) || !ctx.ProtocolMessage.IssuerAddress.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                        throw new SafeError("Provider changed or invalid.");
                    log.Write(LogLevel.Debug, "SSO", "Discovery complete. Preparing provider redirect.", ctx.HttpContext.TraceIdentifier);
                    return Task.CompletedTask;
                },
                OnAuthorizationCodeReceived = ctx =>
                {
                    if (!Active(ctx.Request, ctx.Properties))
                        ctx.Fail("Invalid sign-in request.");
                    else log.Write(LogLevel.Debug, "SSO", "Callback received. Starting authorization code exchange.", ctx.HttpContext.TraceIdentifier);
                    return Task.CompletedTask;
                },
                OnTokenValidated = ctx =>
                {
                    var subject = ctx.Principal?.FindFirst("sub")?.Value;
                    if (!Active(ctx.Request, ctx.Properties) || ctx.SecurityToken.Issuer != provider!.Issuer ||
                        string.IsNullOrWhiteSpace(subject) || subject.Length > 512)
                        ctx.Fail("The identity did not match.");
                    else
                    {
                        ctx.Properties!.Items["verified-sub"] = subject;
                        // Use claims only from this signed ID token, after the remote
                        // handler has also finished its nonce and protocol checks.
                        ctx.HttpContext.Items[tokenKey] = ctx.SecurityToken;
                    }
                    return Task.CompletedTask;
                },
                OnTicketReceived = async ctx =>
                {
                    ctx.HandleResponse();
                    if (Active(ctx.Request, ctx.Properties) && ctx.Properties!.Items.TryGetValue("verified-sub", out var subject)
                        && !string.IsNullOrEmpty(subject))
                    {
                        LocalAccount? member = null;
                        if (!provider!.Allowed(provider.Issuer, subject, ctx.Properties.Items["revision"]))
                        {
                            var db = ctx.HttpContext.RequestServices.GetRequiredService<Store>();
                            // Graph IDs and pairwise OIDC subjects occupy separate namespaces.
                            // Resolve both only after the signed token and exact issuer have been verified.
                            var entra = DirectoryClient.Tenant(provider.Issuer) != null;
                            var objectLink = entra && ctx.HttpContext.Items[tokenKey] is System.IdentityModel.Tokens.Jwt.JwtSecurityToken signed
                                ? DirectoryClient.ObjectLink(provider.Issuer, signed.Claims.FirstOrDefault(c => c.Type == "tid")?.Value,
                                    signed.Claims.FirstOrDefault(c => c.Type == "oid")?.Value) : null;
                            var raw = entra && subject.StartsWith(DirectoryClient.ObjectPrefix, StringComparison.Ordinal) ? null : subject;
                            var matches = await db.Accounts.AsNoTracking().Where(a => a.Issuer == provider.Issuer && a.Subject != null &&
                                (a.Subject == raw || a.Subject == objectLink)).Take(2).ToListAsync();
                            if (matches is [{ Enabled: true } match]) member = match;
                            if (member == null)
                            {
                                await Audit.Write(db, "anonymous:login", "Session", "Denied unmapped OpenID Connect sign-in");
                                Failure(ctx.HttpContext, log, "No enabled account matched the verified issuer and subject. Check the administrator subject or member link.");
                                return;
                            }
                        }
                        if (member != null && ctx.HttpContext.Items[tokenKey] is System.IdentityModel.Tokens.Jwt.JwtSecurityToken token)
                        {
                            var db = ctx.HttpContext.RequestServices.GetRequiredService<Store>();
                            var revisions = await AccessGroups.Match(db, provider.Revision, token.Claims);
                            if (revisions.Length > 0 && token.ValidTo <= DateTime.UtcNow)
                            {
                                Failure(ctx.HttpContext, log, "Mapped group token expired. Check clock synchronization and token lifetime.");
                                return;
                            }
                            await sessions.SignIn(ctx.HttpContext, provider.Revision, member, revisions, token.ValidTo);
                        }
                        else await sessions.SignIn(ctx.HttpContext, provider.Revision, member);
                        log.Write(LogLevel.Information, "SSO", "Sign-in completed.", ctx.HttpContext.TraceIdentifier);
                        // Complete cross-site navigation before using the Strict session cookie.
                        ctx.Response.ContentType = "text/html; charset=utf-8";
                        await ctx.Response.WriteAsync("""<!doctype html><meta http-equiv="refresh" content="0;url=/"><a href="/">Continue to dashboard</a>""");
                    }
                    else Failure(ctx.HttpContext, log, "Provider settings changed or identity missing. Restart sign-in and check the public origin.");
                },
                OnRemoteFailure = ctx =>
                {
                    ctx.HandleResponse();
                    Failure(ctx.HttpContext, log, "Callback failed. " + SsoConnection.Explain(ctx.Failure, callback: true));
                    return Task.CompletedTask;
                }
            };
        });
        services.AddLogging(l => l.AddFilter("Microsoft.AspNetCore.Authentication.OpenIdConnect", LogLevel.None)
            .AddFilter("Microsoft.IdentityModel", LogLevel.None));
    }

    public static void MapManagerSso(this WebApplication app)
    {
        app.MapPost("/security/sso", app.Services.GetRequiredService<SingleSignOn>().Save)
            .RequireAuthorization(p => p.RequireRole("Administrator")).RequireRateLimiting("signin");
        app.MapPost("/security/sso/test", SsoConnection.Test)
            .RequireAuthorization(p => p.RequireRole("Administrator")).RequireRateLimiting("account-changes");
        app.MapPost("/security/directory/save", DirectorySearch.Save)
            .RequireAuthorization(p => p.RequireRole("Administrator")).RequireRateLimiting("account-changes");
        app.MapPost("/security/directory/search", DirectorySearch.Search)
            .RequireAuthorization(p => p.RequireRole("Administrator")).RequireRateLimiting("directory-search");
        app.MapPost("/sso", async (HttpContext ctx, SingleSignOn config, IAntiforgery csrf, OperationLog log) =>
        {
            if (config.Current is not { } provider || !provider.Matches(ctx.Request) || !await csrf.IsRequestValidAsync(ctx))
            {
                log.Write(LogLevel.Warning, "SSO", "Sign-in request rejected. Reload the sign-in page and check the public origin and proxy headers.", ctx.TraceIdentifier);
                ctx.Response.StatusCode = 400;
                return;
            }
            try
            {
                log.Write(LogLevel.Debug, "SSO", "Starting OpenID Connect challenge.", ctx.TraceIdentifier);
                await ctx.ChallengeAsync("oidc", new AuthenticationProperties { Items = { ["revision"] = provider.Revision }, RedirectUri = "/" });
            }
            catch (Exception ex) when (!ctx.Response.HasStarted)
            {
                Failure(ctx, log, "Challenge failed. " + SsoConnection.Explain(ex));
            }
        }).RequireRateLimiting("signin");
    }
}
