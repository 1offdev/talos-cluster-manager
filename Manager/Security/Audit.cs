using Microsoft.EntityFrameworkCore;
using System.Globalization;

namespace Manager;

[Index(nameof(JobId), nameof(Id))]
[Index(nameof(Actor), nameof(Id))]
internal sealed class AuditEvent
{
    public long Id { get; set; }
    public long Stamp { get; init; } = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
    public required string Actor { get; init; }
    public required string Category { get; init; }
    public required string Action { get; init; }
    public int? JobId { get; init; }
}

internal record AuditRow(long Id, long Stamp, string Actor, string Category, string Action, int? JobId, string? Cluster);

internal static class Audit
{
    // Additive migration for databases created before auditing. Events stay in the
    // same transaction as the associated change, including raw SQL worker updates.
    internal static Task Schema(Store db) => db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS AuditEvents (
            Id INTEGER PRIMARY KEY AUTOINCREMENT, Stamp INTEGER NOT NULL, Actor TEXT NOT NULL,
            Category TEXT NOT NULL, Action TEXT NOT NULL, JobId INTEGER);
        CREATE INDEX IF NOT EXISTS IX_AuditEvents_JobId_Id ON AuditEvents(JobId,Id);
        CREATE INDEX IF NOT EXISTS IX_AuditEvents_Actor_Id ON AuditEvents(Actor,Id);
        CREATE TRIGGER IF NOT EXISTS AuditRetention AFTER INSERT ON AuditEvents WHEN NEW.Id % 100 = 0 BEGIN
            DELETE FROM AuditEvents WHERE Id <= NEW.Id - 100000;
        END;
        """);

    internal static async Task Initialize(Store db)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        await Schema(db);
        // Only controlled fields. Never copy request bodies, errors, service logs,
        // complete plans, integration settings, journal text or CLI output.
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER IF NOT EXISTS AuditJobs AFTER UPDATE OF Status ON Jobs WHEN NEW.Status <> OLD.Status BEGIN
                INSERT INTO AuditEvents(Stamp,Actor,Category,Action,JobId)
                VALUES(unixepoch(),'system:jobs','Lifecycle',OLD.Status || ' → ' || NEW.Status,NEW.Id);
            END;
            CREATE TRIGGER IF NOT EXISTS AuditVipAdded AFTER INSERT ON Vips BEGIN
                INSERT INTO AuditEvents(Stamp,Actor,Category,Action) VALUES(unixepoch(),'admin','Inventory','Reserved VIP ' || NEW.Address);
            END;
            CREATE TRIGGER IF NOT EXISTS AuditVipRemoved AFTER DELETE ON Vips BEGIN
                INSERT INTO AuditEvents(Stamp,Actor,Category,Action) VALUES(unixepoch(),'admin','Inventory','Released VIP ' || OLD.Address);
            END;
            DROP TRIGGER IF EXISTS AuditIntegrationStart;
            CREATE TRIGGER AuditIntegrationStart AFTER INSERT ON Integrations WHEN NEW.Status='Queued' BEGIN
                INSERT INTO AuditEvents(Stamp,Actor,Category,Action,JobId)
                VALUES(unixepoch(),'admin','Integration','Queued ' || NEW.App || ' ' || NEW.Version,NEW.JobId);
            END;
            CREATE TRIGGER IF NOT EXISTS AuditIntegrationStatus AFTER UPDATE OF Status ON Integrations WHEN OLD.Status <> NEW.Status BEGIN
                INSERT INTO AuditEvents(Stamp,Actor,Category,Action,JobId)
                VALUES(unixepoch(),CASE WHEN NEW.Status='Queued' THEN 'admin' ELSE 'system:integrations' END,
                    'Integration',NEW.App || ' ' || NEW.Version || ' · ' || NEW.Status,NEW.JobId);
            END;
            CREATE TRIGGER IF NOT EXISTS AuditSnapshotRequest AFTER INSERT ON EtcdRequests BEGIN
                INSERT INTO AuditEvents(Stamp,Actor,Category,Action,JobId)
                VALUES(unixepoch(),'admin','Backup','Requested etcd snapshot',NEW.JobId);
            END;
            CREATE TRIGGER IF NOT EXISTS AuditSnapshot AFTER INSERT ON EtcdCopies BEGIN
                INSERT INTO AuditEvents(Stamp,Actor,Category,Action,JobId)
                VALUES(unixepoch(),'system:etcd','Backup','Started etcd snapshot',NEW.JobId);
            END;
            CREATE TRIGGER IF NOT EXISTS AuditSnapshotResult AFTER UPDATE OF Result ON EtcdCopies WHEN OLD.Result <> NEW.Result BEGIN
                INSERT INTO AuditEvents(Stamp,Actor,Category,Action,JobId)
                VALUES(unixepoch(),'system:etcd','Backup',CASE WHEN NEW.Result='Verified' THEN 'Verified etcd snapshot'
                    ELSE 'Could not verify etcd snapshot' END,NEW.JobId);
            END;
            CREATE TRIGGER IF NOT EXISTS AuditSnapshotRetention AFTER DELETE ON EtcdCopies BEGIN
                INSERT INTO AuditEvents(Stamp,Actor,Category,Action,JobId)
                VALUES(unixepoch(),'system:etcd','Backup','Removed expired snapshot from ' || datetime(OLD.Stamp,'unixepoch') || ' UTC',OLD.JobId);
            END;
            CREATE TRIGGER IF NOT EXISTS AuditWebhook AFTER UPDATE OF State ON WebhookQueue WHEN OLD.State <> NEW.State BEGIN
                INSERT INTO AuditEvents(Stamp,Actor,Category,Action,JobId)
                VALUES(unixepoch(),'system:alerts','Monitoring','Webhook ' || NEW.Event || ' · ' || NEW.State,
                    (SELECT JobId FROM Notifications WHERE Id=NEW.AlertId));
            END;
            CREATE TRIGGER IF NOT EXISTS AuditAcknowledgment AFTER UPDATE OF Acknowledged ON Notifications WHEN OLD.Acknowledged IS NULL BEGIN
                INSERT INTO AuditEvents(Stamp,Actor,Category,Action,JobId)
                VALUES(unixepoch(),'admin','Monitoring','Acknowledged alert ' || NEW.Id,NEW.JobId);
            END;
            CREATE TRIGGER IF NOT EXISTS AuditAlertRules AFTER UPDATE OF Revision ON NotificationSettings BEGIN
                INSERT INTO AuditEvents(Stamp,Actor,Category,Action)
                VALUES(unixepoch(),'admin','Monitoring','Updated alert settings · revision ' || NEW.Revision);
            END;
            """);
        await ActivityNotifications.Initialize(db);
        await tx.CommitAsync();
    }

    // Enlist controlled worker checkpoints in the pending EF unit of work.
    internal static void Step(Store db, Job job, string worker, string action) =>
        db.AuditEvents.Add(new() { Actor = "system:" + worker, Category = "Lifecycle", Action = action, JobId = job.Id });

    internal static Task Write(Store db, string actor, string category, string action, int? jobId = null) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO AuditEvents(Stamp,Actor,Category,Action,JobId)
            VALUES(unixepoch(),{actor},{category},{action},{jobId})
            """);

    internal static async Task<AuditRow[]> Search(Store db, string? actor, string? category, string? term,
        int? jobId, long? before, int limit, CancellationToken ct, long? start = null, long? until = null)
    {
        var query = from e in db.AuditEvents.AsNoTracking()
                    join j in db.Jobs on e.JobId equals j.Id into jobs
                    from j in jobs.DefaultIfEmpty()
                    select new { e, Cluster = j == null ? null : j.Name };
        if (start != null) query = query.Where(x => x.e.Stamp >= start);
        if (until != null) query = query.Where(x => x.e.Stamp < until);
        if (actor is { Length: > 0 }) query = query.Where(x => x.e.Actor == actor);
        if (category is { Length: > 0 }) query = query.Where(x => x.e.Category == category);
        if (jobId != null) query = query.Where(x => x.e.JobId == jobId);
        if (before != null) query = query.Where(x => x.e.Id < before);
        if (term is { Length: > 0 })
        {
            var text = term.ToLowerInvariant();
            query = query.Where(x => x.e.Action.ToLower().Contains(text) || x.e.Actor.ToLower().Contains(text)
                || x.Cluster != null && x.Cluster.ToLower().Contains(text));
        }
        return await query.OrderByDescending(x => x.e.Id).Take(limit)
            .Select(x => new AuditRow(x.e.Id, x.e.Stamp, x.e.Actor, x.e.Category, x.e.Action, x.e.JobId, x.Cluster))
            .ToArrayAsync(ct);
    }
}

internal sealed record AuditFilter(string? Actor, string? Category, string? Term, int? JobId, long? Before, string? From, string? Through)
{
    private static long? Midnight(string? day)
    {
        if (string.IsNullOrWhiteSpace(day)) return null;
        if (!DateTimeOffset.TryParseExact(day, "yyyy-MM-dd", CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal, out var date))
            throw new SafeError("Enter UTC dates in yyyy-MM-dd format.");
        return date.ToUnixTimeSeconds();
    }

    internal Task<AuditRow[]> Read(Store db, int limit, CancellationToken ct)
    {
        var start = Midnight(From);
        var until = Midnight(Through) + 86400;
        if (start >= until) throw new SafeError("Choose an end date on or after the start date.");
        if (Actor?.Length > 48 || Term?.Length > 100 || Category?.Length > 32)
            throw new SafeError("Shorten the search criteria.");
        return Audit.Search(db, Actor?.Trim(), Category?.Trim(), Term?.Trim(), JobId, Before, limit, ct, start, until);
    }

    internal static async Task<IResult> Export(HttpContext http, Store db, Sessions sessions,
        [AsParameters] AuditFilter filter, CancellationToken ct)
    {
        if (!sessions.Valid(http.User)) return Results.Forbid();
        AuditRow[] events;
        try { events = await filter.Read(db, 1001, ct); }
        catch (SafeError ex) { return Results.BadRequest(ex.Message); }
        await Audit.Write(db, "admin", "Download", $"Issued audit export · {Math.Min(events.Length, 1000)} events");
        return Results.File(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
        {
            GeneratedUtc = DateTimeOffset.UtcNow,
            Events = events.Take(1000),
            NextBefore = events.Length > 1000 ? events[999].Id : (long?)null
        }), "application/json", "manager-audit.json");
    }
}
