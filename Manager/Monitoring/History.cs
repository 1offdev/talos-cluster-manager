using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Manager;

public record PerformancePoint(string Machine, long At, double? Cpu, double? Memory, double? Disk, double? Network)
{
    public DateTime Time => DateTimeOffset.FromUnixTimeSeconds(At).UtcDateTime;
}

// Persist only observed vCenter counters. Source timestamps deduplicate overlapping
// windows from multiple tabs and retain gaps when vCenter stops reporting.
public sealed partial class ObservationMonitor
{
    public static async Task Initialize(Store db)
    {
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS PerformanceHistory (
                JobId INTEGER NOT NULL,
                Machine TEXT NOT NULL,
                At INTEGER NOT NULL,
                Cpu REAL, Memory REAL, Disk REAL, Network REAL,
                PRIMARY KEY (JobId, At, Machine)
            );
            CREATE INDEX IF NOT EXISTS IX_PerformanceHistory_At ON PerformanceHistory (At);
            """);
        await Prune(db, CancellationToken.None);
        await Alerts.Initialize(db);
    }

    private static Task Prune(Store db, CancellationToken ct) => db.Database.ExecuteSqlAsync(
        $"DELETE FROM PerformanceHistory WHERE At < {DateTimeOffset.UtcNow.AddHours(-24).ToUnixTimeSeconds()}", ct);

    internal static async Task<PerformancePoint[]> History(Store db, int id, PerformancePoint[] samples, CancellationToken ct)
    {
        await Prune(db, ct);
        if (samples.Length > 0)
        {
            var json = JsonSerializer.Serialize(samples);
            await db.Database.ExecuteSqlAsync($"""
                INSERT OR IGNORE INTO PerformanceHistory (JobId, Machine, At, Cpu, Memory, Disk, Network)
                SELECT {id}, json_extract(value, '$.Machine'), json_extract(value, '$.At'),
                    json_extract(value, '$.Cpu'), json_extract(value, '$.Memory'),
                    json_extract(value, '$.Disk'), json_extract(value, '$.Network')
                FROM json_each({json})
                """, ct);
        }
        // Keep a day of history but send a bounded, five-minute resolution series to the UI.
        return await db.Database.SqlQuery<PerformancePoint>($"""
            SELECT Machine, MAX(At) AS At, AVG(Cpu) AS Cpu, AVG(Memory) AS Memory,
                   AVG(Disk) AS Disk, AVG(Network) AS Network
            FROM PerformanceHistory WHERE JobId = {id}
            GROUP BY Machine, At / 300
            ORDER BY MAX(At), Machine
            """).ToArrayAsync(ct);
    }
}
