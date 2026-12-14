using Microsoft.EntityFrameworkCore;

namespace Manager;

internal static class BackupHealth
{
    internal sealed record Drill(int Historical, long Attempt, int Passed, long? LastPass, long? RecoveryPoint);
    internal sealed record Schedule(int JobId, string Name, string Status, long? LastSuccess, long? LastAttempt,
        string? Result, int Requested)
    {
        public string State(long now, int hours)
        {
            if (Status != "Complete") return $"Suspended · {Status}";
            if (Requested == 1) return "Requested";
            if (Result == "Running") return now - LastAttempt > 900 ? "Interrupted or overdue" : "Capturing";
            if (Result != null && Result != "Verified") return "Last attempt failed";
            if (LastSuccess == null) return "Awaiting verified copy";
            if (LastSuccess > now + 60) return "Check server clock";
            return now - LastSuccess > hours * 3600L + 60 ? "Overdue" : "Within schedule";
        }
    }

    internal static async Task<Schedule[]> Schedules(Store db, BackupSettings settings, CancellationToken ct)
    {
        if (settings.Clusters.Length == 0) return [];
        var stream = settings.Stream;
        // Query across the schedule, independent of the most recent activity page.
        return await db.Database.SqlQuery<Schedule>($"""
            SELECT j.Id AS JobId, j.Name, j.Status,
              (SELECT MAX(c.Stamp) FROM EtcdCopies c JOIN EtcdIntegrity i ON i.ObjectKey=c.ObjectKey
               WHERE c.JobId=j.Id AND c.Stream={stream} AND c.Result='Verified') AS LastSuccess,
              a.Stamp AS LastAttempt, a.Result,
              EXISTS(SELECT 1 FROM EtcdRequests r WHERE r.JobId=j.Id AND r.Stream={stream}) AS Requested
            FROM Jobs j
            LEFT JOIN EtcdCopies a ON a.ObjectKey=(
              SELECT c.ObjectKey FROM EtcdCopies c WHERE c.JobId=j.Id AND c.Stream={stream}
              ORDER BY c.Stamp DESC, c.rowid DESC LIMIT 1)
            """).Where(row => settings.Clusters.Contains(row.JobId)).OrderBy(row => row.Name).ToArrayAsync(ct);
    }

    internal static async Task<Drill[]> Drills(Store db, BackupSettings settings, CancellationToken ct) =>
        await db.Database.SqlQuery<Drill>($"""
            SELECT Historical, Attempt, Passed, LastPass, RecoveryPoint FROM BackupVerifications
            WHERE Stream={settings.Stream} AND Revision={settings.Revision}
            """).OrderBy(row => row.Historical).ToArrayAsync(ct);

    internal static async Task Begin(Store db, BackupSettings settings, bool historical, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO BackupVerifications(Stream,Revision,Historical,Attempt,Passed)
            VALUES({settings.Stream},{settings.Revision},{(historical ? 1 : 0)},{now},0)
            ON CONFLICT(Stream,Historical) DO UPDATE SET
              LastPass=CASE WHEN Revision=excluded.Revision THEN LastPass END,
              RecoveryPoint=CASE WHEN Revision=excluded.Revision THEN RecoveryPoint END,
              Revision=excluded.Revision, Attempt=excluded.Attempt, Passed=0
            """, ct);
    }

    internal static async Task Passed(Store db, BackupSettings settings, DateTime? point, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var stamp = point == null ? (long?)null :
            new DateTimeOffset(DateTime.SpecifyKind(point.Value, DateTimeKind.Utc)).ToUnixTimeSeconds();
        if (await db.Database.ExecuteSqlAsync($"""
            UPDATE BackupVerifications SET LastPass={now}, Passed=1, RecoveryPoint={stamp}
            WHERE Stream={settings.Stream} AND Revision={settings.Revision} AND Historical={(point.HasValue ? 1 : 0)}
            AND EXISTS(SELECT 1 FROM BackupSettings WHERE Revision={settings.Revision})
            """, ct) != 1)
            throw new SafeError("Backup settings changed. Verify the new destination.");
    }
}
