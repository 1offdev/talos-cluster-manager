using System.Globalization;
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
                AccountId TEXT NOT NULL, JobId INTEGER NOT NULL, Actions INTEGER NOT NULL, ExpiresUtc TEXT,
                PRIMARY KEY (AccountId, JobId)
            );
            """);
        if (!await db.Database.SqlQueryRaw<int>(
            "SELECT 1 AS Value FROM pragma_table_info('Grants') WHERE name = 'ExpiresUtc'").AnyAsync())
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE Grants ADD COLUMN ExpiresUtc TEXT");
        if (!await db.Database.SqlQueryRaw<int>(
            "SELECT 1 AS Value FROM pragma_table_info('Accounts') WHERE name = 'ClusterAdmin'").AnyAsync())
            await db.Database.ExecuteSqlRawAsync("ALTER TABLE Accounts ADD COLUMN ClusterAdmin INTEGER NOT NULL DEFAULT 0");
        await AccessGroups.Initialize(db);
        if (!await db.Admins.AnyAsync())
        {
            await db.GroupMembers.ExecuteDeleteAsync();
            await db.AccessGroups.ExecuteDeleteAsync();
            await db.Grants.ExecuteDeleteAsync();
            await db.Accounts.ExecuteDeleteAsync();
        }
        await tx.CommitAsync();
    }

    private static string Describe(ClusterGrant grant) =>
        $"{grant.Actions} ({(grant.ExpiresUtc is DateTime expires ? $"until {expires:yyyy-MM-dd HH:mm} UTC" : "no expiry")})";

    private static IResult Return(string id, string status) =>
        Results.Redirect($"/users?id={(id == "" ? "new" : Uri.EscapeDataString(id))}&status={status}");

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

            var wasSsoOnly = id != "" && account.SsoOnly;
            var ssoOnly = form.ContainsKey("sso-only");
            var password = form["password"].ToString();
            if (ssoOnly)
            {
                if (password != "" || form["confirm"].ToString() != "") return Return(id, "sso-only");
                account.Hash = "";
            }
            else if (account.SsoOnly || password != "" || form["confirm"].ToString() != "")
            {
                if (password.Length is < 14 or > 1024 || string.IsNullOrWhiteSpace(password) || password != form["confirm"].ToString())
                    return Return(id, "invalid");
                account.Hash = hasher.HashPassword(account, password);
            }
            var previousRole = account.ClusterAdmin;
            account.ClusterAdmin = form.ContainsKey("cluster-admin");
            account.Enabled = form.ContainsKey("enabled");
            account.Revision = Guid.NewGuid().ToString("N");
            var oldLink = (account.Issuer, account.Subject);
            var subject = form["subject"].ToString();
            if (form["directory-revision"].ToString() is { Length: > 0 } selected &&
                selected != sso.Current?.Directory?.Revision) return Return(id, "stale");
            if (subject == "") account.Issuer = account.Subject = null;
            else if (subject != account.Subject || form["issuer"].ToString() != account.Issuer)
            {
                if (sso.Current is not { } provider || provider.Issuer != form["issuer"].ToString() ||
                    subject.Length > 512 || subject.Trim() != subject || subject.Any(char.IsControl) ||
                    subject == provider.Subject)
                    return Return(id, "link");
                account.Subject = subject;
                account.Issuer = provider.Issuer;
            }

            // A suspended provider may leave an existing link dormant. Never create an
            // unlinked SSO-only member or silently switch that member to local sign-in.
            if (ssoOnly && (account.Subject == null || account.Issuer == null ||
                (account.Issuer != sso.Current?.Issuer && !wasSsoOnly)))
                return Return(id, "sso-only");

            var grantError = await ReplaceGrants(db, form, account.Id, account.Name);
            if (grantError != null) return Return(id, grantError);
            var reset = id != "" && (!account.Enabled || password != "" || ssoOnly && !wasSsoOnly || form.ContainsKey("reset-passkeys"));
            if (reset)
                await db.Database.ExecuteSqlAsync($"DELETE FROM MemberPasskeys WHERE AccountId = {account.Id}");
            List<string> changes = [account.Name, id == "" ? "created" : "updated", account.Enabled ? "enabled" : "disabled"];
            if (previousRole != account.ClusterAdmin) changes.Add(account.ClusterAdmin ? "cluster administrator granted" : "cluster administrator revoked");
            if (ssoOnly && !wasSsoOnly) changes.Add("SSO only");
            if (!ssoOnly && wasSsoOnly) changes.Add("local sign-in enabled");
            if (id != "" && password != "") changes.Add("password reset");
            if (reset) changes.Add("passkeys cleared");
            if (oldLink != (account.Issuer, account.Subject))
                changes.Add(account.Subject == null ? "SSO unlinked" : oldLink.Subject == null ? "SSO linked" : "SSO link changed");
            await Audit.Write(db, "admin", "Access", string.Join(" · ", changes));
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            sessions.Revoke(account.Id);
            return Return(account.Id, "saved");
        }
        catch (DbUpdateConcurrencyException) { return Return(id, "stale"); }
        catch (DbUpdateException e) when (e.InnerException is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 })
        {
            return Return(id, "duplicate");
        }
        finally { sso.Gate.Release(); }
    }

    // Callers own a transaction. A validation failure rolls back the replacement and its audit rows.
    internal static async Task<string?> ReplaceGrants(Store db, IFormCollection form, string owner, string label)
    {
        var known = (await db.Jobs.Select(j => j.Id).ToListAsync()).ToHashSet();
        var prior = await db.Grants.AsNoTracking().Where(g => g.AccountId == owner).ToDictionaryAsync(g => g.JobId);
        await db.Grants.Where(g => g.AccountId == owner).ExecuteDeleteAsync();
        foreach (var key in form.Keys.Where(k => k.StartsWith("grant-", StringComparison.Ordinal)))
        {
            if (!int.TryParse(key.AsSpan(6), out var job) || key != $"grant-{job}" || !known.Contains(job)) return "invalid";
            var actions = ClusterAction.View;
            foreach (var value in form[key])
            {
                if (!Enum.TryParse<ClusterAction>(value, out var action) || action == ClusterAction.None ||
                    !Enum.IsDefined(action) || value != action.ToString()) return "invalid";
                actions |= action;
            }
            if (actions.HasFlag(ClusterAction.Logs)) actions |= ClusterAction.Monitor;
            var expiration = form[$"expires-{job}"];
            var original = prior.GetValueOrDefault(job)?.ExpiresUtc;
            if (expiration.Count > 1 || original != null && expiration.Count == 0)
                return "expiry";
            DateTime? expiresUtc = null;
            if (expiration.ToString() != "")
            {
                if (!DateTime.TryParseExact(expiration.ToString(), "yyyy-MM-dd'T'HH:mm", CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed) ||
                    parsed <= DateTime.UtcNow && parsed != original)
                    return "expiry";
                expiresUtc = parsed;
            }
            var grant = new ClusterGrant { AccountId = owner, JobId = job, Actions = actions, ExpiresUtc = expiresUtc };
            db.Grants.Add(grant);
            if (!prior.Remove(job, out var before))
                await Audit.Write(db, "admin", "Access", $"{label} · granted {Describe(grant)}", job);
            else if (before.Actions != actions || before.ExpiresUtc != expiresUtc)
                await Audit.Write(db, "admin", "Access", $"{label} · {Describe(before)} → {Describe(grant)}", job);
        }
        foreach (var removed in prior.Values)
            await Audit.Write(db, "admin", "Access", $"{label} · revoked {Describe(removed)}", removed.JobId);
        return null;
    }
}
