using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Manager;

[Index(nameof(Name), IsUnique = true)]
internal sealed class AccessGroup
{
    // Existing Grants rows use a 32-digit GUID owner. Keep a separate key space for groups.
    public string Id { get; set; } = "group:" + Guid.NewGuid().ToString("N");
    public required string Name { get; set; }
    public bool Enabled { get; set; }
    public string? Mapping { get; set; }
    public string? Provider { get; set; }
    [System.ComponentModel.DataAnnotations.ConcurrencyCheck]
    public string Revision { get; set; } = Guid.NewGuid().ToString("N");
}

[PrimaryKey(nameof(GroupId), nameof(AccountId))]
internal sealed class GroupMember
{
    public required string GroupId { get; set; }
    public required string AccountId { get; set; }
}

internal static class AccessGroups
{
    internal static Task Initialize(Store db) => db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS AccessGroups (
            Id TEXT PRIMARY KEY NOT NULL, Name TEXT NOT NULL, Enabled INTEGER NOT NULL,
            Mapping TEXT, Provider TEXT, Revision TEXT NOT NULL);
        CREATE UNIQUE INDEX IF NOT EXISTS IX_AccessGroups_Name ON AccessGroups(Name);
        CREATE TABLE IF NOT EXISTS GroupMembers (
            GroupId TEXT NOT NULL, AccountId TEXT NOT NULL,
            PRIMARY KEY(GroupId,AccountId));
        """);

    private static IResult Return(string id, string status) =>
        Results.Redirect($"/groups?id={Uri.EscapeDataString(id)}&status={status}");

    internal static async Task<IResult> Save(HttpContext http, Store db, IAntiforgery csrf, Sessions sessions,
        SingleSignOn sso, IPasswordHasher<Admin> hasher)
    {
        if (!sessions.Valid(http.User) || !await csrf.IsRequestValidAsync(http)) return Results.BadRequest();
        var form = await http.Request.ReadFormAsync();
        var id = form["id"].ToString();
        if (id != "" && !Regex.IsMatch(id, @"\Agroup:[0-9a-f]{32}\z")) return Results.BadRequest();
        var password = form["admin-password"].ToString();
        var admin = await db.Admins.AsNoTracking().SingleAsync();
        if (password.Length is < 14 or > 1024 || hasher.VerifyHashedPassword(admin, admin.Hash, password) == PasswordVerificationResult.Failed)
            return Return(id, "password");

        await sso.Gate.WaitAsync(http.RequestAborted);
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(http.RequestAborted);
            if (!sessions.Valid(http.User)) return Results.Unauthorized();
            var name = form["name"].ToString().Trim().ToLowerInvariant();
            var group = id == "" ? new AccessGroup { Name = name } : await db.AccessGroups.FindAsync(id);
            if (group == null || id != "" && group.Revision != form["revision"].ToString()) return Return(id, "stale");
            if (!Regex.IsMatch(name, @"\A[a-z0-9][a-z0-9._-]{0,47}\z") || name == "admin" || name != group.Name)
                return Return(id, "name");
            var mapping = form["mapping"].ToString();
            var members = form["member"].Select(x => x ?? "").ToHashSet(StringComparer.Ordinal);
            if (mapping != "" && (mapping.Length > 256 || mapping.Any(char.IsControl) || mapping.Trim() != mapping ||
                sso.Current == null || form["provider"].ToString() != sso.Current.Revision || form["mapping"].Count != 1))
                return Return(id, "mapping");
            var enabled = form.ContainsKey("enabled");
            if (members.Count > 0 && mapping != "" || enabled && members.Count == 0 && mapping == "")
                return Return(id, "members");

            var before = (await db.GroupMembers.Where(x => x.GroupId == group.Id).Select(x => x.AccountId).ToArrayAsync()).ToHashSet();
            var relevant = before.Union(members).ToArray();
            var names = await db.Accounts.Where(a => relevant.Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => a.Name);
            if (members.Any(m => !names.ContainsKey(m))) return Return(id, "members");

            var label = $"Group {group.Name}";
            if (id == "") db.AccessGroups.Add(group);
            group.Revision = Guid.NewGuid().ToString("N");
            group.Enabled = enabled;
            group.Mapping = mapping == "" ? null : mapping;
            group.Provider = mapping == "" ? null : sso.Current!.Revision;
            await db.GroupMembers.Where(x => x.GroupId == group.Id).ExecuteDeleteAsync();
            foreach (var member in members)
            {
                db.GroupMembers.Add(new() { GroupId = group.Id, AccountId = member });
                if (!before.Contains(member)) await Audit.Write(db, "admin", "Access", $"{label} · added {names[member]}");
            }
            foreach (var member in before.Except(members))
                await Audit.Write(db, "admin", "Access", $"{label} · removed {names.GetValueOrDefault(member, "former account")}");
            var error = await Accounts.ReplaceGrants(db, form, group.Id, label);
            if (error != null) return Return(id, error);

            var source = mapping == "" ? "local membership" : "OpenID Connect mapping";
            await Audit.Write(db, "admin", "Access",
                $"{label} · {(id == "" ? "created" : "updated")} · {(enabled ? "enabled" : "disabled")} · {source}");
            await db.SaveChangesAsync();
            await tx.CommitAsync();
            return Return(group.Id, "saved");
        }
        catch (DbUpdateConcurrencyException) { return Return(id, "stale"); }
        catch (DbUpdateException ex) when (ex.InnerException is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 })
        {
            return Return(id, "duplicate");
        }
        finally { sso.Gate.Release(); }
    }

    // Resolve only exact signed claim values at login. Persist neither the full
    // token nor the provider's group list. Editing a group invalidates its revision.
    internal static async Task<string[]> Match(Store db, string provider, IEnumerable<Claim> claims)
    {
        var values = claims.Where(c => c.Type == "groups" && c.ValueType == ClaimValueTypes.String &&
                c.Value.Length is > 0 and <= 256).Select(c => c.Value).Distinct(StringComparer.Ordinal).Take(513).ToArray();
        if (values.Length is 0 or > 512) return [];
        return await db.AccessGroups.AsNoTracking()
            .Where(g => g.Enabled && g.Provider == provider && g.Mapping != null && values.Contains(g.Mapping))
            .Select(g => g.Revision).ToArrayAsync();
    }
}
