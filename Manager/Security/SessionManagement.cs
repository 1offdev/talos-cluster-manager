using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Manager;

public sealed partial class Sessions
{
    // The public reference is independent of the session claim in the authentication cookie.
    internal record SessionInfo(Guid Reference, string Name, string Method, DateTimeOffset Expires, bool Current);

    private bool Visible(ClaimsPrincipal principal, Session session) =>
        (Valid(principal) || session.AccountId == principal.FindFirstValue("local")) &&
        (session.Provider == null || session.Provider == Provider) && session.Expires > DateTimeOffset.UtcNow;

    internal SessionInfo[] List(ClaimsPrincipal principal, bool allAccounts)
    {
        if (!Authenticated(principal)) return [];
        var current = principal.FindFirstValue("session");
        var account = principal.FindFirstValue("local");
        return active.Where(pair => Visible(principal, pair.Value) && (allAccounts || pair.Value.AccountId == account))
            .Select(pair => new SessionInfo(pair.Value.Reference, pair.Value.Name, pair.Value.Method,
                pair.Value.Expires, pair.Key == current))
            .OrderByDescending(s => s.Current).ThenByDescending(s => s.Expires).Take(100).ToArray();
    }

    internal async Task RecordSignIn(HttpContext context, ClaimsPrincipal principal)
    {
        var session = active[principal.FindFirstValue("session")!];
        var db = context.RequestServices.GetRequiredService<Store>();
        var action = $"Signed in with {session.Method} · {session.Reference:N}";
        if (session.GroupRevisions.Length > 0)
        {
            var groups = await db.AccessGroups.Where(g => g.Enabled && g.Provider == session.Provider &&
                session.GroupRevisions.Contains(g.Revision)).OrderBy(g => g.Name).Select(g => g.Name).ToArrayAsync();
            if (groups.Length > 0) action += $" · Mapped groups · {string.Join(", ", groups)}";
        }
        await Audit.Write(db, session.Name, "Session", action);
    }

    internal async Task<IResult> RevokeOne(HttpContext http, Store db, IAntiforgery csrf)
    {
        if (!Authenticated(http.User) || !await csrf.IsRequestValidAsync(http)) return Results.BadRequest();
        var form = await http.Request.ReadFormAsync();
        if (!Guid.TryParseExact(form["reference"], "N", out var reference)) return Results.BadRequest();
        var target = active.FirstOrDefault(pair => pair.Value.Reference == reference);
        if (target.Value == null || !Visible(http.User, target.Value) || target.Key == http.User.FindFirstValue("session"))
            return Results.NotFound();
        await Audit.Write(db, http.User.Identity!.Name!, "Session", $"Requested sign-out for {target.Value.Name} · {reference:N}");
        active.TryRemove(target.Key, out _);
        return Results.Redirect(Valid(http.User) && form["scope"] == "all" ? "/sessions?ended=true" : "/my-security?ended=true");
    }

    internal async Task<IResult> ChangePassword(HttpContext http, Store db, IAntiforgery csrf,
        IPasswordHasher<Admin> adminHasher, IPasswordHasher<LocalAccount> memberHasher)
    {
        if (!Authenticated(http.User) || !await csrf.IsRequestValidAsync(http)) return Results.BadRequest();
        var form = await http.Request.ReadFormAsync();
        var current = form["current"].ToString();
        var replacement = form["replacement"].ToString();
        const string page = "/my-security";
        if (current.Length is < 14 or > 1024 || replacement.Length is < 14 or > 1024 ||
            string.IsNullOrWhiteSpace(replacement) || replacement != form["repeat"].ToString() || replacement == current)
            return Results.Redirect(page + "?change=invalid");

        // Serialize with local sign-in so an old password cannot issue a new session after revocation.
        await provision.WaitAsync(http.RequestAborted);
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(http.RequestAborted);
            if (!Authenticated(http.User)) return Results.Unauthorized();
            var actor = http.User.Identity!.Name!;
            if (Valid(http.User))
            {
                var admin = await db.Admins.SingleAsync();
                if (adminHasher.VerifyHashedPassword(admin, admin.Hash, current) == PasswordVerificationResult.Failed)
                    return await Denied();
                admin.Hash = adminHasher.HashPassword(admin, replacement);
            }
            else
            {
                var account = await db.Current(http.User).SingleOrDefaultAsync();
                if (account == null || account.SsoOnly || memberHasher.VerifyHashedPassword(account, account.Hash, current) == PasswordVerificationResult.Failed)
                    return await Denied();
                account.Hash = memberHasher.HashPassword(account, replacement);
                account.Revision = Guid.NewGuid().ToString("N");
            }
            await db.SaveChangesAsync();
            await Audit.Write(db, actor, "Access", "Changed own local password and revoked sessions");
            await tx.CommitAsync();
            Revoke(http.User.FindFirstValue("local"));
            await http.SignOutAsync();
            return Results.Redirect("/login?changed=true");

            async Task<IResult> Denied()
            {
                await Audit.Write(db, actor, "Access", "Denied local password change");
                await tx.CommitAsync();
                return Results.Redirect(page + "?change=denied");
            }
        }
        finally { provision.Release(); }
    }
}
