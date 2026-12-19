using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Manager;

internal sealed record EndpointState(string Url, string? Username, string[] Profiles, string[] Dependencies, string Revision)
{
    internal static async Task<EndpointState> Read(Store db, Vault vault, Admin admin, Uri uri)
    {
        var entries = vault.Connections(admin);
        var existing = entries.SingleOrDefault(c => new Uri(c.Url) == uri);
        var url = existing?.Url ?? uri.AbsoluteUri;
        var profiles = await Manager.Profiles.List(db, url);
        var primary = entries.FirstOrDefault()?.Url;
        var jobs = await db.Jobs.AsNoTracking().Where(j => j.Status != "Destroyed")
            .Select(j => new { j.Intent, j.Name }).OrderBy(j => j.Name).ToArrayAsync();
        var dependencies = jobs.Where(j => (JsonSerializer.Deserialize<Plan>(j.Intent)!.VCenter ?? primary) == url)
            .Select(j => j.Name).ToArray();
        var revision = SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { admin.Credentials, profiles, dependencies })));
        return new(url, existing?.Username, profiles.Select(p => p.Name).ToArray(), dependencies, Convert.ToHexString(revision));
    }

    internal void Validate(string handoff)
    {
        if (handoff == "keep") return;
        if (Dependencies.Length > 0)
            throw new SafeError("Keep the current settings. Existing deployments depend on this connection.");
        if (handoff == "replace" && Username != null) return;
        if (handoff == "create" && Username == null && Profiles.Length == 0) return;
        throw new SafeError("The saved connection or profiles changed. Read inventory again.");
    }
}

public partial class ConsoleService
{
    internal async Task<bool> HasCleanupRecords()
    {
        await using var db = await Authorized();
        return await db.Database.SqlQueryRaw<int>(
            "SELECT 1 AS Value FROM SetupInventory WHERE Origin <> 'Reused' LIMIT 1").AnyAsync();
    }

    internal async Task<EndpointState> ReviewRemoval(string endpoint)
    {
        await using var db = await Authorized();
        var admin = await db.Admins.SingleAsync();
        if (vault.Read(admin, selectedEndpoint).Url != endpoint) throw new SafeError("Select this connection again.");
        return await EndpointState.Read(db, vault, admin, new Uri(endpoint));
    }

    internal async Task RemoveConnection(EndpointState review, string confirmation)
    {
        await using var db = await Authorized();
        await using var tx = await db.Database.BeginTransactionAsync();
        var admin = await db.Admins.SingleAsync();
        if (confirmation != review.Url || vault.Read(admin, selectedEndpoint).Url != review.Url)
            throw new SafeError("Confirm the selected vCenter URL.");
        var current = await EndpointState.Read(db, vault, admin, new Uri(review.Url));
        if (current.Dependencies.Length > 0) throw new SafeError("Deployments still depend on this connection.");
        if (current.Revision != review.Revision) throw new SafeError("Settings changed. Review removal again.");
        var entries = vault.Connections(admin);
        var index = Array.FindIndex(entries, c => c.Url == review.Url);
        await SetupEndpoints.ForgetConnection(db, vault, admin, current);
        await Audit.Write(db, "admin", "Inventory", $"Removed vCenter #{index + 1} and {current.Profiles.Length} local profiles");
        await tx.CommitAsync();
        selectedEndpoint = null;
    }
}
