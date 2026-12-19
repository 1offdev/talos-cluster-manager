using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Manager;

// Setup is an attended operation. Only layout defaults, inventory receipts, audit checkpoints and
// explicitly accepted service credentials can cross the request boundary.
internal static partial class SetupEndpoints
{
    private static readonly SemaphoreSlim Applying = new(1, 1);

    public static Task Initialize(Store db) => db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS SetupDefaults (Id INTEGER PRIMARY KEY, Layout TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS SetupInventory (
            Instance TEXT NOT NULL, Principal TEXT NOT NULL COLLATE NOCASE, Resource TEXT NOT NULL,
            Origin TEXT NOT NULL, PRIMARY KEY(Instance,Principal,Resource));
        """);

    internal static async Task<SetupTemplate> Defaults(Store db)
    {
        var raw = await db.Database.SqlQueryRaw<string>("SELECT Layout AS Value FROM SetupDefaults WHERE Id=1").SingleOrDefaultAsync();
        return raw == null ? SetupTemplate.Default : JsonSerializer.Deserialize<SetupTemplate>(raw)!;
    }

    public static async Task<IResult> Handle(HttpContext ctx, Sessions sessions, Store db, IAntiforgery csrf,
        ITools tools, Vault vault, IDataProtectionProvider protection, OperationLog log)
    {
        ctx.Response.Headers.CacheControl = "no-store";
        if (ctx.Request.ContentType?.Split(';')[0] != "application/x-www-form-urlencoded" ||
            ctx.Request.ContentLength is null or > 128000 || !sessions.Valid(ctx.User) || !await csrf.IsRequestValidAsync(ctx)) return Results.BadRequest();
        if (!SingleSignOn.ValidOrigin(ctx.Request.Scheme + "://" + ctx.Request.Host.Value))
            return Results.Json(new { error = "Use HTTPS or localhost for temporary administrator access." });
        var form = await ctx.Request.ReadFormAsync();
        string Field(string key) => form[key].ToString().Trim();
        var action = Field("step");
        var applying = action == "apply";
        if (applying && !Applying.Wait(0)) return Results.Json(new { error = "Another setup is applying. Review again after it finishes." });
        var stage = "";
        var changes = new List<string>();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        limit.CancelAfter(TimeSpan.FromMinutes(applying ? 10 : 3));
        var ct = limit.Token;
        try
        {
            var template = new SetupTemplate(Field("root"), Field("prefix"),
                Field("environments").Split(',', StringSplitOptions.TrimEntries), form.ContainsKey("pools"));
            if (action == "template")
            {
                template.Validate();
                await using var templateTx = await db.Database.BeginTransactionAsync(ct);
                var layout = JsonSerializer.Serialize(template);
                await db.Database.ExecuteSqlAsync($"INSERT OR REPLACE INTO SetupDefaults(Id,Layout) VALUES(1,{layout})", ct);
                await Audit.Write(db, "admin", "Inventory", "Updated vCenter setup layout defaults");
                await templateTx.CommitAsync(ct);
                return Results.Json(new { saved = true });
            }
            if (!Uri.TryCreate(Field("endpoint"), UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
                uri.UserInfo != "" || uri.PathAndQuery != "/" || uri.Fragment != "")
                throw new SafeError("Enter an HTTPS vCenter origin without credentials or a path.");
            var admin = new Connection(uri.AbsoluteUri, Field("operator"), form["temporary"].ToString(), Field("ca"));
            var placement = new Placement(Field("datacenter"), Field("compute"), Field("pool"), Field("datastore"), Field("network"), Field("folder"));
            var state = await EndpointState.Read(db, vault, await db.Admins.AsNoTracking().SingleAsync(ct), uri);
            if (action == "inventory")
            {
                var inventory = await new Vmware(tools).Discover(admin, placement, ct);
                var suggested = Field("mode") == "cleanup"
                    ? await new VCenterSetup(tools, admin, ct).SuggestParents(inventory, placement, await CleanupLocations(db, state.Url, ct), template)
                    : null;
                return Results.Json(new { inventory, state, suggested });
            }
            var setup = new VCenterSetup(tools, admin, ct);
            var request = new SetupRequest(placement, template, Field("account"), form.ContainsKey("resume"));
            if (action == "export" && Field("mode") == "export")
            {
                var layout = await setup.ExportLayout(request, Field("domain"));
                var export = await setup.Scripts(layout, readOnlyReview: true);
                await Audit.Write(db, "admin", "Inventory", $"Generated vCenter setup scripts from read-only inventory · {layout.Principal}");
                return Results.Json(new { plan = layout, permissions = VCenterSetup.Roles, scripts = export });
            }
            if (action == "verify" && Field("mode") == "verify")
            {
                var verified = await setup.VerifyExisting(request);
                await Audit.Write(db, "admin", "Inventory", $"Verified vCenter placement privileges · {request.Account}");
                return Results.Json(new { verified = true, profiles = verified, principal = admin.Username });
            }
            if (Field("mode") is "export" or "verify" || action != "review" && !applying) return Results.BadRequest();
            if (Field("mode") == "cleanup")
            {
                var cleanup = new SetupRequest(placement, template, Field("account"), true);
                return await Cleanup(ctx, sessions, db, tools, vault, protection, admin, state, cleanup, applying, ct);
            }
            var handoff = Field("handoff");
            state.Validate(handoff);
            if (handoff != "keep" && Field("revision") != state.Revision)
                throw new SafeError("Settings changed. Read inventory again.");
            var plan = await setup.Review(request);
            var protector = protection.CreateProtector("vcenter-setup-review-v1").ToTimeLimitedDataProtector();
            // Free space is advisory and fluctuates independently of the reviewed inventory IDs.
            var snapshot = JsonSerializer.Serialize(new { admin.Url, admin.CaPem, handoff, state.Revision, plan = plan with { Labels = [.. plan.Labels.Take(4), plan.Labels[5]] } });
            if (!applying)
            {
                await Audit.Write(db, "admin", "Inventory", "Reviewed vCenter service account and environment layout");
                var (scripts, scriptsError) = await setup.TryScripts(plan);
                return Results.Json(new { plan, scripts, scriptsError, permissions = VCenterSetup.Roles, ticket = protector.Protect(snapshot, TimeSpan.FromMinutes(10)) });
            }
            if (Field("confirmation") != plan.Principal || !Matches(protector, Field("ticket"), snapshot))
                throw new SafeError("Review expired, confirmation mismatched or inventory changed. Review again.");
            var password = form["service-password"].ToString();
            if (password != form["repeat"].ToString()) throw new SafeError("The service passwords do not match.");
            async Task Checkpoint(string step)
            {
                ct.ThrowIfCancellationRequested();
                if (!sessions.Valid(ctx.User)) throw new SafeError("Administrator session ended.");
                if (stage != "") changes.Add(stage);
                stage = step;
                await Audit.Write(db, "admin", "Inventory", "vCenter setup · " + step);
            }
            var profiles = await setup.Apply(plan, password, Checkpoint, (resource, created) =>
                RecordInventory(db, plan, resource, created ? "Created" : "Reused", ct));
            var outcome = handoff switch
            {
                "create" => "Save limited connection and placement profiles",
                "replace" => "Replace credentials and TLS trust, retaining existing profiles",
                _ => "Keep manager settings unchanged"
            };
            await Checkpoint(outcome);
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            if (handoff != "keep")
            {
                var saved = await db.Admins.SingleAsync(ct);
                var current = await EndpointState.Read(db, vault, saved, uri);
                current.Validate(handoff);
                if (current.Revision != state.Revision)
                    throw new SafeError("Settings changed during setup. Review the connection again.");
                var service = new Connection(current.Url, plan.Principal, password, admin.CaPem);
                var connections = vault.Connections(saved);
                if (handoff == "create")
                {
                    connections = [.. connections, service];
                    foreach (var profile in profiles) await Profiles.Save(db, service.Url, profile, null);
                }
                else connections[Array.FindIndex(connections, c => c.Url == current.Url)] = service;
                saved.Credentials = vault.Seal("vcenter", JsonSerializer.Serialize(connections));
                await db.SaveChangesAsync(ct);
            }
            await Audit.Write(db, "admin", "Inventory", "Verified vCenter setup · " + outcome);
            await tx.CommitAsync(ct);
            return Results.Json(new { complete = true, profiles, plan.Principal, handoff });
        }
        catch (Exception e)
        {
            var message = e switch
            {
                SafeError safe => safe.Message,
                OperationCanceledException => "Setup stopped or timed out.",
                HttpRequestException => "The SSO administration request failed. Check HTTPS trust, hostname and the local SSO endpoint.",
                _ => "Setup could not verify the response. Check vCenter SSO, inventory and effective permissions."
            };
            if (e is DirectoryReadFailure directory)
            {
                var reference = log.Write(LogLevel.Error, "vCenter", directory.Message, ctx.TraceIdentifier);
                message += $" Reference {reference}.";
            }
            if (stage != "")
            {
                await Audit.Write(db, "admin", "Inventory", "vCenter setup stopped · verify " + stage);
                message = $"Stopped at “{stage}”. {message} Check vCenter before resuming. Earlier changes remain. Nothing was automatically removed.";
            }
            return Results.Json(new { error = message, changes });
        }
        finally { if (applying) Applying.Release(); }
    }

    private static bool Matches(ITimeLimitedDataProtector protector, string ticket, string expected)
    {
        try { return protector.Unprotect(ticket) == expected; }
        catch (Exception e) when (e is CryptographicException or FormatException) { return false; }
    }
}
