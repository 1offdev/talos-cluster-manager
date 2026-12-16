using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Manager;

internal static class DirectorySearch
{
    public static async Task<IResult> Save(HttpContext ctx, Store db, Sessions sessions, IAntiforgery csrf,
        SingleSignOn sso, OperationLog log, Vault vault, IPasswordHasher<Admin> hasher, IOptionsMonitorCache<OpenIdConnectOptions> cache)
    {
        if (!sessions.Valid(ctx.User) || !await csrf.IsRequestValidAsync(ctx)) return Results.BadRequest();
        var ct = ctx.RequestAborted;
        var form = await ctx.Request.ReadFormAsync(ct);
        var admin = await db.Admins.SingleAsync(ct);
        if (form["admin-password"].ToString() is not { Length: >= 14 and <= 1024 } password ||
            hasher.VerifyHashedPassword(admin, admin.Hash, password) == PasswordVerificationResult.Failed)
            return Redirect("password");
        if (sso.Current is not { } provider || provider.Revision != form["provider"].ToString() ||
            (provider.Directory?.Revision ?? "") != form["revision"].ToString()) return Redirect("stale");
        DirectorySettings? settings = null;
        if (form["action"] != "disable")
        {
            settings = DirectorySettings.Create(provider, form);
            if (settings == null || !form.ContainsKey("confirmed")) return Redirect("invalid");
            try
            {
                await DirectoryClient.Find(settings, provider.Ca, "username", "directory-check", ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                await Audit.Write(db, "admin", "Access", "Directory connection test failed");
                log.Write(LogLevel.Warning, "SSO", Error(e), ctx.TraceIdentifier);
                return Redirect("test");
            }
        }
        await sso.Gate.WaitAsync(ct);
        try
        {
            if (sso.Current != provider || !sessions.Valid(ctx.User)) return Redirect("stale");
            var updated = provider with { Directory = settings };
            var data = vault.Seal("oidc", JsonSerializer.Serialize(updated));
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlAsync($"UPDATE Sso SET Protected={data} WHERE Id=1", ct);
            await Audit.Write(db, "admin", "Access", settings == null ? "Disabled directory search" : $"Configured {settings.Kind} directory search");
            await tx.CommitAsync(ct);
            sso.Current = updated;
            cache.TryRemove("oidc");
            return Redirect(settings == null ? "disabled" : "saved");
        }
        finally { sso.Gate.Release(); }

        static IResult Redirect(string state) => Results.Redirect("/security/directory?status=" + state);
    }

    private static string Error(Exception e) => e switch
    {
        SafeError safe => safe.Message,
        OperationCanceledException => "The directory timed out. Check network access.",
        HttpRequestException => "Check the directory endpoint, network access, HTTPS certificate and trusted CA.",
        _ => "The directory did not return a valid response. Check the connector and endpoint."
    };

    public static async Task<IResult> Search(HttpContext ctx, Store db, Sessions sessions, IAntiforgery csrf, SingleSignOn sso)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        if (!sessions.Valid(ctx.User) || !await csrf.IsRequestValidAsync(ctx)) return Results.BadRequest();
        var ct = ctx.RequestAborted;
        var form = await ctx.Request.ReadFormAsync(ct);
        if (sso.Current is not { Directory: { } settings } provider || form["revision"].ToString() != settings.Revision)
            return Results.Conflict();
        var term = form["term"].ToString().Trim();
        var field = form["field"].ToString();
        if (field is not ("username" or "email" or "firstName" or "lastName") ||
            term.Length is < 2 or > 128 || term.Any(char.IsControl) || term.Contains('*')) return Results.BadRequest();
        DirectoryUser[] users;
        try { users = await DirectoryClient.Find(settings, provider.Ca, field, term, ct); }
        catch (Exception e) when (!ct.IsCancellationRequested)
        {
            await Audit.Write(db, "admin", "Access", "Directory search failed");
            return Results.Json(new { error = Error(e) });
        }
        if (provider != sso.Current || !sessions.Valid(ctx.User)) return Results.Conflict();
        var ids = users.Select(u => u.Subject).ToArray();
        var linked = await db.Accounts.AsNoTracking().Where(a => a.Issuer == provider.Issuer &&
            a.Subject != null && ids.Contains(a.Subject)).Select(a => a.Subject).ToListAsync(ct);
        await Audit.Write(db, "admin", "Access", $"Searched {settings.Kind} directory by {field}");
        return Results.Json(new
        {
            more = users.Length > DirectoryClient.Limit,
            users = users.Take(DirectoryClient.Limit).Select(u => new
            {
                u.Username,
                u.Name,
                u.Email,
                u.Subject,
                reason = u.Disabled ? "Disabled" : u.Subject == "" ? "Missing identity" :
                    u.Subject == provider.Subject || linked.Contains(u.Subject) ? "Already linked" :
                    users.Count(other => other.Subject == u.Subject) > 1 ? "Ambiguous identity" : ""
            })
        });
    }
}
