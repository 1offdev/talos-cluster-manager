using Manager;
using Microsoft.EntityFrameworkCore;
using System.Security.Claims;

internal static class AccessWindowChecks
{
    internal static async Task Run(Store db, LocalAccount member, ClaimsPrincipal principal,
        Sessions sessions, ConsoleService service)
    {
        // Recreate the prior schema in the disposable account fixture, including a real grant.
        db.Admins.Add(new Admin { Hash = "unused" });
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE Grants DROP COLUMN ExpiresUtc");
        await Accounts.Initialize(db);
        await Accounts.Initialize(db);
        var persisted = await db.Grants.AsNoTracking().SingleAsync();
        if (persisted.ExpiresUtc != null || !await ClusterAccess.Allows(db, sessions, principal, 1, ClusterAction.Retry))
            throw new Exception("Migration failed to preserve the existing unrestricted grant.");
        if ((await service.Jobs()).Single() is { HasKubeconfig: true } or { HasTalosconfig: true })
            throw new Exception("Unassigned credential metadata was exposed.");

        await db.Grants.ExecuteUpdateAsync(s => s.SetProperty(g => g.ExpiresUtc, DateTime.UtcNow.AddMinutes(-1)));
        if ((await service.Jobs()).Length != 0 ||
            await ClusterAccess.Allows(db, sessions, principal, 1, ClusterAction.View))
            throw new Exception("Expired cluster remained visible.");
        try { await service.Retry(1); throw new Exception("An expired grant allowed a mutation."); }
        catch (SafeError ex) when (ex.Message.StartsWith("Access denied")) { }
        if (await db.Jobs.AnyAsync(j => j.Status != "Paused")) throw new Exception("Denied retry changed the deployment.");
        await db.Grants.ExecuteUpdateAsync(s => s.SetProperty(g => g.ExpiresUtc, DateTime.UtcNow.AddMinutes(10)));
        if (!await ClusterAccess.Allows(db, sessions, principal, 1, ClusterAction.Retry))
            throw new Exception("Future grant unavailable.");
        if (await ClusterAccess.Allows(db, sessions, principal, 1, ClusterAction.None))
            throw new Exception("Administrator-only operation granted to a member.");

        // A role, account or OIDC revision cannot be substituted on an active server session.
        foreach (var replacement in new[] { new Claim(ClaimTypes.Role, "Administrator"), new Claim("local", "another"),
            new Claim("revision", "other"), new Claim("sso", "other") })
        {
            var claims = principal.Claims.Where(c => c.Type != replacement.Type).Append(replacement);
            var other = new ClaimsPrincipal(new ClaimsIdentity(claims, "local-cookie"));
            if (sessions.Authenticated(other) || await ClusterAccess.Allows(db, sessions, other, 1, ClusterAction.View))
                throw new Exception("Incorrect session binding.");
        }
        await Passkeys.Initialize(db);
        var originalHandle = await db.Database.SqlQueryRaw<string>("SELECT Handle AS Value FROM ManagerPasskeys").SingleAsync();
        await Passkeys.Initialize(db);
        var currentHandle = await db.Database.SqlQueryRaw<string>("SELECT Handle AS Value FROM ManagerPasskeys").SingleAsync();
        if (originalHandle == member.Id || originalHandle != currentHandle) throw new Exception("Administrator WebAuthn handle changed.");
        Console.WriteLine("PASS grant migration, expiry, credential metadata, mutation denial and session role binding");
    }
}
