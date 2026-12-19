using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Manager;

internal static partial class SetupEndpoints
{
    private sealed record Entry(string Resource, string Origin);

    private static Task RecordInventory(Store db, SetupPlan plan, string key, string origin, CancellationToken ct)
    {
        var instance = plan.Request.Parent.Datacenter.Split('/')[0];
        return db.Database.ExecuteSqlAsync($"""
            INSERT INTO SetupInventory(Instance,Principal,Resource,Origin)
            VALUES({instance},{plan.Principal},{key},{origin})
            ON CONFLICT(Instance,Principal,Resource) DO UPDATE SET Origin=excluded.Origin
            WHERE excluded.Origin='Created'
            """, ct);
    }

    private static async Task<IResult> Cleanup(HttpContext ctx, Sessions sessions, Store db, ITools tools, Vault vault,
        IDataProtectionProvider protection, Connection admin, EndpointState state, SetupRequest request, bool applying, CancellationToken ct)
    {
        var form = await ctx.Request.ReadFormAsync(ct);
        if (!form.ContainsKey("remove-access")) throw new SafeError("Confirm removal of matching local settings and permissions.");
        var options = new CleanupOptions(form.ContainsKey("remove-folders"), form.ContainsKey("remove-pools"),
            form.ContainsKey("remove-roles"), form.ContainsKey("remove-account"));
        var instance = request.Parent.Datacenter.Split('/')[0];
        var setup = new VCenterSetup(tools, admin, ct);
        var protector = protection.CreateProtector("vcenter-cleanup-review-v1").ToTimeLimitedDataProtector();
        if (state.Dependencies.Length > 0) throw new SafeError("Finish cluster teardown before cleanup. Check deployments on this connection.");
        var layout = await setup.Review(request, cleanup: true);
        var principal = layout.Principal;
        var entries = await db.Database.SqlQuery<Entry>($"""
            SELECT Resource, Origin FROM SetupInventory WHERE Instance={instance} AND Principal={principal}
            """).ToDictionaryAsync(e => e.Resource, e => e.Origin, ct);
        async Task<Plan[]> CheckJobs()
        {
            var rows = await db.Jobs.AsNoTracking().Select(j => new { j.Intent, j.Status }).ToArrayAsync(ct);
            var history = new List<Plan>();
            foreach (var row in rows)
            {
                var plan = JsonSerializer.Deserialize<Plan>(row.Intent)!;
                if (!plan.Placement.Datacenter.StartsWith(instance + "/", StringComparison.Ordinal)) continue;
                if (row.Status != "Destroyed") throw new SafeError("Another deployment still uses this vCenter instance. Check all saved connections.");
                history.Add(plan);
            }
            return history.ToArray();
        }
        var cleanup = await setup.InspectCleanup(layout, options, entries, await CheckJobs());
        var otherResources = await db.Database.SqlQuery<string>($"""
            SELECT DISTINCT Resource AS Value FROM SetupInventory WHERE Instance={instance} AND Principal<>{principal}
            """).ToHashSetAsync(ct);
        if (cleanup.Items.Any(i => i.Remove && i.Kind is ("Folder" or "Pool" or "Role") && otherResources.Contains(i.Key)))
            throw new SafeError("A selected resource also appears in another account’s setup. Leave that category unchecked and review shared access.");
        bool MatchesAccount(string username) => username.Equals(principal, StringComparison.OrdinalIgnoreCase) ||
            username.Equals(cleanup.Layout.Domain + "\\" + request.Account, StringComparison.OrdinalIgnoreCase);
        var local = state.Username != null && MatchesAccount(state.Username);
        if (vault.Connections(await db.Admins.AsNoTracking().SingleAsync(ct)).Any(c => c.Url != state.Url && MatchesAccount(c.Username)))
            throw new SafeError("Another saved connection uses this account. Check shared access before cleanup.");
        if (state.Username != null && !local)
            throw new SafeError("A different account is saved. Review and remove that local connection before cleaning up this environment.");
        var snapshot = JsonSerializer.Serialize(new { admin.Url, admin.CaPem, admin.Username, state.Revision, options, cleanup });
        if (!applying)
        {
            await Audit.Write(db, "admin", "Inventory", $"Reviewed vCenter cleanup · {principal}");
            var (scripts, scriptsError) = await setup.TryScripts(cleanup.Layout, cleanup);
            return Results.Json(new { cleanup, scripts, scriptsError, endpoint = admin.Url, local, state.Profiles, ticket = protector.Protect(snapshot, TimeSpan.FromMinutes(10)) });
        }
        if (form["confirmation"].ToString() != principal || !form.ContainsKey("exclusive") ||
            !Matches(protector, form["ticket"].ToString(), snapshot))
            throw new SafeError("Cleanup review expired, inventory changed or confirmation mismatched. Review again.");
        var removed = new List<string>();
        var stage = "Confirm inventory and local settings";
        try
        {
            await using (var tx = await db.Database.BeginTransactionAsync(ct))
            {
                var saved = await db.Admins.SingleAsync(ct);
                if (!sessions.Valid(ctx.User) || (await EndpointState.Read(db, vault, saved, new Uri(admin.Url))).Revision != state.Revision)
                    throw new SafeError("Session or connection changed.");
                await CheckJobs();
                // Record explicitly confirmed legacy candidates before removing their evidence.
                foreach (var item in cleanup.Items.Where(i => i.Origin == "Unverified" && entries.Count == 0))
                    await RecordInventory(db, cleanup.Layout, item.Key, item.Remove ? "Operator confirmed" : "Unverified", ct);
                if (local)
                {
                    await ForgetConnection(db, vault, saved, state);
                    await Audit.Write(db, "admin", "Inventory", $"Cleanup · removed local connection for {principal} and {state.Profiles.Length} profiles");
                }
                await Audit.Write(db, "admin", "Inventory", $"Approved vCenter cleanup · {principal} · {instance}");
                await tx.CommitAsync(ct);
            }
            if (local) removed.Add("Local connection and profiles");
            foreach (var item in cleanup.Items.Where(i => i.Remove))
            {
                stage = $"{item.Kind} {item.Name} · {item.Id}";
                ct.ThrowIfCancellationRequested();
                if (!sessions.Valid(ctx.User)) throw new SafeError("Administrator session ended.");
                await CheckJobs();
                await Audit.Write(db, "admin", "Inventory", $"Cleanup · removing {stage}");
                await setup.RemoveItem(cleanup.Layout, item);
                removed.Add(stage);
                await db.Database.ExecuteSqlAsync($"""
                    DELETE FROM SetupInventory WHERE Instance={instance} AND Principal={principal} AND Resource={item.Key}
                    """, ct);
                await Audit.Write(db, "admin", "Inventory", $"Cleanup · verified removal of {stage}");
            }
            return Results.Json(new { complete = true, removed });
        }
        catch (Exception e)
        {
            await Audit.Write(db, "admin", "Inventory", $"Cleanup stopped · inspect {stage}");
            var detail = e is SafeError safe ? safe.Message : "Outcome uncertain.";
            return Results.Json(new { error = $"Stopped at {stage}. {detail} Check vCenter tasks before a new review. Completed changes remain.", changes = removed });
        }
    }

    internal static async Task ForgetConnection(Store db, Vault vault, Admin admin, EndpointState state)
    {
        var remaining = vault.Connections(admin).Where(c => c.Url != state.Url).ToArray();
        admin.Credentials = remaining.Length == 0 ? null : vault.Seal("vcenter", JsonSerializer.Serialize(remaining));
        await db.Database.ExecuteSqlAsync($"DELETE FROM EnvironmentProfiles WHERE Endpoint = {state.Url}");
        await db.SaveChangesAsync();
    }
}
