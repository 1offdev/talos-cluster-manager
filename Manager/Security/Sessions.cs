using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Manager;

public sealed partial class Sessions(string tokenPath)
{
    private sealed record Session(string? AccountId, string? Revision, string? Provider, DateTimeOffset Expires,
        string Name, string Method, bool ClusterAdmin, Guid Reference, string[] GroupRevisions)
    {
        public Conversation Help { get; } = new();
    }
    private readonly ConcurrentDictionary<string, Session> active = new();
    readonly SemaphoreSlim provision = new(1);
    public volatile string? Provider;
    internal bool ClusterAdmin(ClaimsPrincipal user) => Authenticated(user) && user.IsInRole("ClusterAdministrator");
    internal bool CanUseTerminal(ClaimsPrincipal user) => Valid(user) || ClusterAdmin(user);
    public bool Valid(ClaimsPrincipal user) => Authenticated(user) && user.IsInRole("Administrator");

    public bool Authenticated(ClaimsPrincipal user)
    {
        if (user.Identity?.IsAuthenticated != true ||
            !active.TryGetValue(user.FindFirstValue("session") ?? "", out var session) ||
            session.Expires <= DateTimeOffset.UtcNow ||
            session.ClusterAdmin != user.IsInRole("ClusterAdministrator") ||
            session.AccountId != user.FindFirstValue("local") ||
            session.Revision != user.FindFirstValue("revision") ||
            session.Provider != user.FindFirstValue("sso") ||
            session.Provider != null && session.Provider != Provider) return false;
        // A session ID is valid only for the role and account that created it.
        return session.AccountId == null
            ? user.IsInRole("Administrator") && !user.IsInRole("Member")
            : user.IsInRole("Member") && !user.IsInRole("Administrator");
    }

    private void EndSession(string id)
    {
        if (active.TryRemove(id, out var ended)) ended.Help.Clear();
    }

    internal void Revoke(string? accountId, string? except = null)
    {
        foreach (var pair in active)
            if (pair.Value.AccountId == accountId && pair.Key != except) EndSession(pair.Key);
    }

    public async Task<IResult> RevokeOthers(HttpContext context, IAntiforgery csrf)
    {
        if (!Authenticated(context.User) || !await csrf.IsRequestValidAsync(context)) return Results.BadRequest();
        await Audit.Write(context.RequestServices.GetRequiredService<Store>(), context.User.Identity!.Name!, "Session", "Requested revocation of other sessions");
        Revoke(context.User.FindFirstValue("local"), context.User.FindFirstValue("session"));
        return Results.Redirect("/my-security?revoked=true");
    }

    public async Task Initialize(Store db)
    {
        if (await db.Admins.AnyAsync()) File.Delete(tokenPath);
        else if (!File.Exists(tokenPath))
            await File.WriteAllTextAsync(tokenPath, Convert.ToHexString(RandomNumberGenerator.GetBytes(24)) + "\n");
    }

    public async Task<IResult> Login(HttpContext context, IAntiforgery csrf, Store db, IPasswordHasher<Admin> hasher, IPasswordHasher<LocalAccount> memberHasher)
    {
        if (!await csrf.IsRequestValidAsync(context)) return Results.BadRequest();
        var form = await context.Request.ReadFormAsync();
        string password = form["password"].ToString();
        async Task<IResult> Denied()
        {
            await Audit.Write(db, "anonymous:login", "Session", "Denied password sign-in");
            var log = context.RequestServices.GetRequiredService<OperationLog>();
            var reference = log.Write(LogLevel.Warning, "Sign-in", "Password sign-in or initial setup denied. Check the account status and credentials.", context.TraceIdentifier);
            return Results.Redirect($"/login?error=1&ref={reference}");
        }
        if (password.Length is < 14 or > 1024 || string.IsNullOrWhiteSpace(password)) return await Denied();
        var username = form["username"].ToString().Trim().ToLowerInvariant();
        LocalAccount? member = null;
        await provision.WaitAsync();
        try
        {
            var admin = await db.Admins.SingleOrDefaultAsync();
            if (admin == null)
            {
                var token = (await File.ReadAllTextAsync(tokenPath)).Trim();
                if (token.Length != 48 || token != form["token"].ToString().Trim() || password != form["confirm"].ToString()) return await Denied();
                admin = new Admin { Hash = "" };
                admin.Hash = hasher.HashPassword(admin, password);
                db.AuditEvents.Add(new() { Actor = "admin", Category = "Access", Action = "Provisioned local administrator" });
                db.Add(admin);
                await db.SaveChangesAsync();
                File.Delete(tokenPath);
            }
            else if (username is not ("" or "admin"))
            {
                if (username.Length > 48) return await Denied();
                member = await db.Accounts.SingleOrDefaultAsync(a => a.Name == username);
                if (member == null || member.SsoOnly)
                {
                    // Keep the same expensive comparison on an unknown username.
                    hasher.VerifyHashedPassword(admin, admin.Hash, password);
                    return await Denied();
                }
                if (memberHasher.VerifyHashedPassword(member, member.Hash, password) == PasswordVerificationResult.Failed || !member.Enabled)
                    return await Denied();
            }
            else if (hasher.VerifyHashedPassword(admin, admin.Hash, password) == PasswordVerificationResult.Failed) return await Denied();
            await SignIn(context, null, member);
            context.RequestServices.GetRequiredService<OperationLog>().Write(LogLevel.Debug, "Sign-in", "Password sign-in completed.", context.TraceIdentifier);
            return Results.Redirect("/");
        }
        finally { provision.Release(); }
    }

    public Task SignIn(HttpContext context) => SignIn(context, null);

    public Task SignIn(HttpContext context, string? provider, LocalAccount? account = null) =>
        SignIn(context, provider, account, [], DateTimeOffset.MaxValue);

    internal string[] GroupRevisions(ClaimsPrincipal user) =>
        Authenticated(user) && active.TryGetValue(user.FindFirstValue("session")!, out var session)
            ? session.GroupRevisions : [];

    internal async Task SignIn(HttpContext context, string? provider, LocalAccount? account,
        string[] groupRevisions, DateTimeOffset validTo)
    {
        if (account?.SsoOnly == true && (provider == null || provider != Provider || account.Subject == null))
            throw new SafeError("This account requires single sign-on.");
        var id = Guid.NewGuid().ToString("N");
        foreach (var pair in active)
            if (pair.Value.Expires <= DateTimeOffset.UtcNow) EndSession(pair.Key);
        if (context.User.FindFirstValue("session") is { } old) EndSession(old);
        var now = DateTimeOffset.UtcNow;
        var expires = now.AddHours(8);
        if (groupRevisions.Length != 0)
        {
            if (account?.Subject == null || provider == null || provider != Provider || validTo <= now)
                throw new SafeError("Sign in again to refresh your group membership.");
            expires = validTo < now.AddHours(1) ? validTo : now.AddHours(1);
        }
        var method = provider != null ? "OpenID Connect" : context.Request.Path.StartsWithSegments("/passkeys") ? "passkey" : "password";
        var session = new Session(account?.Id, account?.Revision, provider, expires, account?.Name ?? "admin", method, account?.ClusterAdmin == true, Guid.NewGuid(), groupRevisions);
        var identity = new ClaimsIdentity([
            new(ClaimTypes.Name, account?.Name ?? "admin"),
            new(ClaimTypes.Role, account == null ? "Administrator" : "Member"),
            new("session", id)
        ], CookieAuthenticationDefaults.AuthenticationScheme);
        if (account != null)
        {
            if (account.ClusterAdmin) identity.AddClaim(new(ClaimTypes.Role, "ClusterAdministrator"));
            identity.AddClaim(new("local", account.Id));
            if (account.SsoOnly) identity.AddClaim(new("sso-only", "true"));
            identity.AddClaim(new("revision", account.Revision));
        }
        if (provider != null) identity.AddClaim(new("sso", provider));
        active[id] = session;
        try
        {
            await context.SignInAsync(new ClaimsPrincipal(identity), new AuthenticationProperties { ExpiresUtc = expires });
        }
        catch { EndSession(id); throw; }
    }

    public async Task<IResult> Logout(HttpContext context, IAntiforgery csrf)
    {
        if (!await csrf.IsRequestValidAsync(context)) return Results.BadRequest();
        EndSession(context.User.FindFirstValue("session")!);
        await context.SignOutAsync();
        await Audit.Write(context.RequestServices.GetRequiredService<Store>(), context.User.Identity!.Name!, "Session", "Signed out");
        return Results.Redirect("/login");
    }
}
