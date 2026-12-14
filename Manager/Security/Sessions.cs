using System.Collections.Concurrent;
using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Manager;

public sealed class Sessions(string tokenPath)
{
    readonly ConcurrentDictionary<string, DateTimeOffset> expiry = new();
    readonly SemaphoreSlim provision = new(1);
    public volatile string? Provider;
    public bool Valid(ClaimsPrincipal user) => Authenticated(user) && user.IsInRole("Administrator");

    public bool Authenticated(ClaimsPrincipal user) =>
        (user.IsInRole("Administrator") || user.IsInRole("Member")) &&
        (user.FindFirstValue("sso") is not string version || version == Provider) &&
        expiry.TryGetValue(user.FindFirstValue("session") ?? "", out var until) && until > DateTimeOffset.UtcNow;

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
        var denied = Results.Redirect("/login?error=1");
        if (password.Length is < 14 or > 1024 || string.IsNullOrWhiteSpace(password)) return denied;
        var username = form["username"].ToString().Trim().ToLowerInvariant();
        LocalAccount? member = null;
        await provision.WaitAsync();
        try
        {
            var admin = await db.Admins.SingleOrDefaultAsync();
            if (admin == null)
            {
                var token = (await File.ReadAllTextAsync(tokenPath)).Trim();
                if (token.Length != 48 || token != form["token"].ToString().Trim() || password != form["confirm"].ToString()) return denied;
                admin = new Admin { Hash = "" };
                admin.Hash = hasher.HashPassword(admin, password);
                db.Add(admin);
                await db.SaveChangesAsync();
                File.Delete(tokenPath);
            }
            else if (username is not ("" or "admin"))
            {
                if (username.Length > 48) return denied;
                member = await db.Accounts.SingleOrDefaultAsync(a => a.Name == username);
                if (member == null)
                {
                    // Keep the same expensive comparison on an unknown username.
                    hasher.VerifyHashedPassword(admin, admin.Hash, password);
                    return denied;
                }
                if (memberHasher.VerifyHashedPassword(member, member.Hash, password) == PasswordVerificationResult.Failed || !member.Enabled)
                    return denied;
            }
            else if (hasher.VerifyHashedPassword(admin, admin.Hash, password) == PasswordVerificationResult.Failed) return denied;
        }
        finally { provision.Release(); }
        await SignIn(context, null, member);
        return Results.Redirect("/");
    }

    public Task SignIn(HttpContext context) => SignIn(context, null);

    public async Task SignIn(HttpContext context, string? provider, LocalAccount? account = null)
    {
        var id = Guid.NewGuid().ToString("N");
        foreach (var pair in expiry) if (pair.Value <= DateTimeOffset.UtcNow) expiry.TryRemove(pair.Key, out _);
        expiry[id] = DateTimeOffset.UtcNow.AddHours(8);
        var identity = new ClaimsIdentity([
            new(ClaimTypes.Name, account?.Name ?? "admin"),
            new(ClaimTypes.Role, account == null ? "Administrator" : "Member"),
            new("session", id)
        ], CookieAuthenticationDefaults.AuthenticationScheme);
        if (account != null)
        {
            identity.AddClaim(new("local", account.Id));
            identity.AddClaim(new("revision", account.Revision));
        }
        if (provider != null) identity.AddClaim(new("sso", provider));
        await context.SignInAsync(new ClaimsPrincipal(identity), new AuthenticationProperties { ExpiresUtc = expiry[id] });
    }

    public async Task<IResult> Logout(HttpContext context, IAntiforgery csrf)
    {
        if (!await csrf.IsRequestValidAsync(context)) return Results.BadRequest();
        expiry.TryRemove(context.User.FindFirstValue("session")!, out _);
        await context.SignOutAsync();
        return Results.Redirect("/login");
    }
}
