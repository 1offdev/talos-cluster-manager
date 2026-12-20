using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace Manager;

public record ProfileTopology(int Controls, int Workers, bool Schedule, bool Separate, WorkerGroup[] Groups);

public record EnvironmentProfile(string Name, Placement Placement, int ControlCpu, int ControlRam,
    int WorkerCpu, int WorkerRam, int Disk, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProfileTopology? Layout = null)
{
    public void Validate(Inventory current)
    {
        if (!Regex.IsMatch(Name, @"\A[a-zA-Z0-9][a-zA-Z0-9 _.-]{0,47}\z") || Name != Name.Trim())
            throw new SafeError("Use a profile name of up to 48 letters, numbers, spaces, dots, underscores or hyphens. Start with a letter or number.");
        if (ControlCpu is < 2 or > 64 || WorkerCpu is < 2 or > 64 ||
            ControlRam is < 4 or > 256 || WorkerRam is < 4 or > 256 || Disk is < 50 or > 2048)
            throw new SafeError("Check CPU, memory and disk limits.");
        if (Layout is { } t)
        {
            Topology.Validate(new Plan(Name, "", Placement, ControlCount: t.Controls, WorkerCount: t.Workers,
                ScheduleControls: t.Schedule, SeparateControls: t.Separate, Groups: t.Groups));
            foreach (var g in t.Groups)
                if (g.Pool != null && !current.Pools.Any(r => r.Id == g.Pool) ||
                    g.Network != null && !current.Networks.Any(r => r.Id == g.Network) ||
                    g.Datastore != null && !current.Datastores.Any(r => r.Id == g.Datastore) ||
                    g.Folder != null && !current.Folders.Any(r => r.Id == g.Folder))
                    throw new SafeError($"Review unavailable placement overrides for group {g.Name}.");
        }
        var p = Placement;
        if (!current.Datacenters.Any(r => r.Id == p.Datacenter) || !current.Computes.Any(r => r.Id == p.Compute) ||
            !current.Pools.Any(r => r.Id == p.Pool) || !current.Datastores.Any(r => r.Id == p.Datastore) ||
            !current.Networks.Any(r => r.Id == p.Network) || !current.Folders.Any(r => r.Id == p.Folder))
            throw new SafeError("Profile placement changed. Refresh inventory and review the selected resources.");
    }
}

public static class Profiles
{
    // Existing installations use EnsureCreated. Add this independent table without rebuilding Jobs.
    public static Task Initialize(Store db) => db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS EnvironmentProfiles (
            Endpoint TEXT NOT NULL,
            Name TEXT COLLATE NOCASE NOT NULL,
            DefaultsJson TEXT NOT NULL,
            PRIMARY KEY (Endpoint, Name)
        )
        """);

    internal static async Task<EnvironmentProfile[]> List(Store db, string endpoint)
    {
        var rows = await db.Database.SqlQuery<string>(
            $"SELECT DefaultsJson AS Value FROM EnvironmentProfiles WHERE Endpoint = {endpoint} ORDER BY Name").ToArrayAsync();
        return rows.Select(r => JsonSerializer.Deserialize<EnvironmentProfile>(r)!).ToArray();
    }

    internal static async Task Save(Store db, string endpoint, EnvironmentProfile profile, EnvironmentProfile? previous)
    {
        var data = JsonSerializer.Serialize(profile);
        int changed = previous == null
            ? await db.Database.ExecuteSqlAsync($"""
                INSERT INTO EnvironmentProfiles (Endpoint, Name, DefaultsJson)
                VALUES ({endpoint}, {profile.Name}, {data}) ON CONFLICT DO NOTHING
                """)
            : await db.Database.ExecuteSqlAsync($"""
                UPDATE EnvironmentProfiles SET DefaultsJson = {data}
                WHERE Endpoint = {endpoint} AND Name = {profile.Name} AND DefaultsJson = {JsonSerializer.Serialize(previous)}
                """);
        if (changed != 1) throw new SafeError("Profile already exists or changed in another session. Refresh inventory and try again.");
    }
}

public partial class ConsoleService
{
    public async Task<EnvironmentProfile[]> ListProfiles()
    {
        await using var db = await Authorized();
        return await Profiles.List(db, vault.Read(await db.Admins.SingleAsync(), selectedEndpoint).Url);
    }

    public async Task SaveProfile(EnvironmentProfile profile, EnvironmentProfile? previous)
    {
        await using var db = await Authorized();
        var c = vault.Read(await db.Admins.SingleAsync(), selectedEndpoint);
        profile.Validate(await vm.DiscoverPlacement(c, profile.Placement, CancellationToken.None));
        await using var tx = await db.Database.BeginTransactionAsync();
        if (vault.Read(await db.Admins.AsNoTracking().SingleAsync(), c.Url) != c)
            throw new SafeError("Connection changed. Review placement again.");
        await Profiles.Save(db, c.Url, profile, previous);
        await Audit.Write(db, "admin", "Inventory", $"Saved profile {profile.Name}");
        await tx.CommitAsync();
    }
}
