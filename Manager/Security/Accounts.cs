using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Manager;

internal static class Accounts
{
    public static async Task Initialize(Store db)
    {
        // EnsureCreated skips schema changes on existing manager installations.
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS Accounts (
                Id TEXT NOT NULL PRIMARY KEY, Name TEXT NOT NULL, Hash TEXT NOT NULL,
                Enabled INTEGER NOT NULL, Issuer TEXT, Subject TEXT, Revision TEXT NOT NULL
            );
            CREATE UNIQUE INDEX IF NOT EXISTS IX_Accounts_Name ON Accounts(Name);
            CREATE UNIQUE INDEX IF NOT EXISTS IX_Accounts_Issuer_Subject ON Accounts(Issuer, Subject);
            CREATE TABLE IF NOT EXISTS Grants (
                AccountId TEXT NOT NULL, JobId INTEGER NOT NULL, Actions INTEGER NOT NULL,
                PRIMARY KEY (AccountId, JobId)
            );
            """);
        if (!await db.Admins.AnyAsync())
        {
            await db.Grants.ExecuteDeleteAsync();
            await db.Accounts.ExecuteDeleteAsync();
        }
        await tx.CommitAsync();
    }

    private static IResult Return(string id, string status) =>
        Results.Redirect($"/users?id={Uri.EscapeDataString(id)}&status={status}");

    public static async Task<IResult> Save(HttpContext ctx, Store db, IAntiforgery csrf, Sessions sessions,
        SingleSignOn sso, IPasswordHasher<Admin> adminHasher, IPasswordHasher<LocalAccount> hasher)
    {
        if (!sessions.Valid(ctx.User) || !await csrf.IsRequestValidAsync(ctx)) return Results.BadRequest();
        var form = await ctx.Request.ReadFormAsync();
        string id = form["id"].ToString();
        if (id != "" && !Guid.TryParseExact(id, "N", out _)) return Results.BadRequest();
        var admin = await db.Admins.SingleAsync();
        string check = form["admin-password"].ToString();
        if (check.Length is < 14 or > 1024 || adminHasher.VerifyHashedPassword(admin, admin.Hash, check) == PasswordVerificationResult.Failed)
            return Return(id, "password");

        // Serialize account linking with OIDC reconfiguration. One issuer/subject pair
        // must never identify both the administrator and another account.
        await sso.Gate.WaitAsync(ctx.RequestAborted);
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync();
            var name = form["username"].ToString().Trim().ToLowerInvariant();
            var account = id == "" ? new LocalAccount { Name = name } : await db.Accounts.FindAsync(id);
            if (account == null || id != "" && account.Revision != form["revision"].ToString())
                return Return(id, "stale");
            if (id == "")
            {
                if (!Regex.IsMatch(name, @"\A[a-z0-9][a-z0-9._-]{0,47}\z") || name == "admin")
                    return Return(id, "name");
                db.Accounts.Add(account);
            }

            var password = form["password"].ToString();
            if (id == "" || password != "")
            {
                if (password.Length is < 14 or > 1024 || string.IsNullOrWhiteSpace(password) || password != form["confirm"].ToString())
                    return Return(id, "invalid");
                account.Hash = hasher.HashPassword(account, password);
            }
            account.Enabled = form.ContainsKey("enabled");
            account.Revision = Guid.NewGuid().ToString("N");
            var subject = form["subject"].ToString();
            if (subject == "") account.Issuer = account.Subject = null;
            else if (subject != account.Subject || form["issuer"].ToString() != account.Issuer)
            {
                if (sso.Current is not { } provider || provider.Issuer != form["issuer"].ToString() ||
                    subject.Length > 512 || string.IsNullOrWhiteSpace(subject) || subject.Any(char.IsControl) ||
                    subject == provider.Subject)
                    return Return(id, "link");
                account.Subject = subject;
                account.Issuer = provider.Issuer;
            }

            var known = (await db.Jobs.Select(j => j.Id).ToListAsync()).ToHashSet();
            await db.Grants.Where(g => g.AccountId == account.Id).ExecuteDeleteAsync();
            foreach (var key in form.Keys.Where(k => k.StartsWith("grant-", StringComparison.Ordinal)))
            {
                if (!int.TryParse(key.AsSpan(6), out var job) || !known.Contains(job)) return Results.BadRequest();
                var actions = ClusterAction.View;
                foreach (var value in form[key])
                {
                    if (!Enum.TryParse<ClusterAction>(value, out var action) || action == ClusterAction.None ||
                        !Enum.IsDefined(action)) return Results.BadRequest();
                    actions |= action;
                }
                if (actions.HasFlag(ClusterAction.Logs)) actions |= ClusterAction.Monitor;
                db.Grants.Add(new ClusterGrant { AccountId = account.Id, JobId = job, Actions = actions });
            }
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return Return(account.Id, "saved");
        }
        catch (DbUpdateConcurrencyException) { return Return(id, "stale"); }
        catch (DbUpdateException e) when (e.InnerException is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 })
        {
            return Return(id, "duplicate");
        }
        finally { sso.Gate.Release(); }
    }
}
