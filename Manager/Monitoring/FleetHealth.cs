using Microsoft.EntityFrameworkCore;

namespace Manager;

internal sealed record HealthHour(int JobId, long Hour, long Captured, int Good, int Issues, int Unknown,
    string Versions, long? TalosExpiry, long? KubernetesExpiry)
{
    internal bool Stale => DateTimeOffset.UtcNow.ToUnixTimeSeconds() - Captured > 90;
    internal DateTime Time => DateTimeOffset.FromUnixTimeSeconds(Hour).UtcDateTime;
}

internal sealed record FleetReview(Job Job, HealthHour? Latest, int Good, int Issues, int Unknown)
{
    internal string? TalosTarget => UpgradeIntent.Next(Job.Plan.TalosVersion);
    internal string? KubernetesTarget => MaintenanceIntent.NextKubernetes(Job.Plan.KubernetesVersion);
    internal bool HasUpdate => !Job.Plan.Imported && (TalosTarget != null || KubernetesTarget != null);
    internal string Policy => Job.Plan.Imported ? "Read-only import" :
        Job.Status != "Complete" ? Job.Status :
        Job.Plan.TalosVersion != TalosEngine.Version && TalosTarget == null ||
        Job.Plan.KubernetesVersion != TalosEngine.Kubernetes && KubernetesTarget == null ? "No approved path" :
        HasUpdate ? "Patch available" : "At approved versions";

    internal static FleetReview For(Job job, IEnumerable<HealthHour> hours)
    {
        var rows = hours.ToArray();
        return new(job, rows.MaxBy(x => x.Captured), rows.Sum(x => x.Good), rows.Sum(x => x.Issues), rows.Sum(x => x.Unknown));
    }
}

internal static class FleetHealth
{
    internal static Task Initialize(Store db) => db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS HealthHours (
            JobId INTEGER NOT NULL, Hour INTEGER NOT NULL, Captured INTEGER NOT NULL,
            Good INTEGER NOT NULL, Issues INTEGER NOT NULL, Unknown INTEGER NOT NULL, Versions TEXT NOT NULL,
            TalosExpiry INTEGER, KubernetesExpiry INTEGER, PRIMARY KEY(JobId,Hour));
        CREATE INDEX IF NOT EXISTS IX_HealthHours_Hour ON HealthHours(Hour);
        """);

    // Treat missing evidence as unknown. A node's OS image and kubelet version
    // do not establish the server versions required by upgrade preflight.
    internal static string Versions(Plan plan, Node[] expected, KubeMachine[]? observed)
    {
        if (plan.Imported) return "Read-only";
        if (observed == null || expected.Length == 0) return "Unknown";
        var complete = observed.Length == expected.Length;
        foreach (var node in expected)
        {
            var matches = observed.Where(x => x.Machine == node.Name).ToArray();
            if (matches.Length != 1) { complete = false; continue; }
            var machine = matches[0];
            var os = machine.OperatingSystem;
            var talos = os.StartsWith("Talos ", StringComparison.Ordinal) ? os.Split(' ')[^1].TrimStart('v') : "";
            var kubelet = machine.Version.TrimStart('v');
            if (Version.TryParse(talos, out _))
            {
                if (talos != plan.TalosVersion.TrimStart('v')) return "Drift";
            }
            else complete = false;
            if (Version.TryParse(kubelet, out _))
            {
                if (kubelet != plan.KubernetesVersion.TrimStart('v')) return "Drift";
            }
            else complete = false;
        }
        return complete ? "Match" : "Unknown";
    }

    internal static async Task Record(Store db, Job job, ClusterObservation? sample, long stamp, CancellationToken ct)
    {
        var nodes = job.Nodes.Where(n => !n.Removed && !n.Removing).ToArray();
        var readiness = sample?.Readiness;
        var known = sample != null && !sample.Stale && readiness is { Stale: false };
        var failed = known && (readiness!.Api is "Not ready" or "Unavailable" ||
            readiness.Reported != null && (readiness.Reported != nodes.Length || readiness.Ready != nodes.Length) ||
            sample!.Etcd?.Converged == false);
        var good = known && !failed && readiness!.Api == "Ready" && readiness.Reported == nodes.Length &&
            nodes.Length > 0 && nodes.All(n => readiness.NodeStatus(n) == "Ready") && sample!.Etcd?.Converged == true;
        var versions = sample is { Stale: false } ? Versions(job.Plan, nodes, sample.Machines) : "Unknown";
        static long? Timestamp(DateTime? expiry) => expiry.HasValue ? new DateTimeOffset(expiry.Value).ToUnixTimeSeconds() : null;
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO HealthHours(JobId, Hour, Captured, Good, Issues, Unknown, Versions, TalosExpiry, KubernetesExpiry)
            VALUES({job.Id},{stamp - stamp % 3600},{stamp},{(good ? 1 : 0)},{(failed ? 1 : 0)},
                   {(good || failed ? 0 : 1)},{versions},{Timestamp(sample?.TalosExpiry)},{Timestamp(sample?.KubernetesExpiry)})
            ON CONFLICT(JobId,Hour) DO UPDATE SET
                Captured=excluded.Captured, Good=Good+excluded.Good, Issues=Issues+excluded.Issues,
                Unknown=Unknown+excluded.Unknown, Versions=excluded.Versions,
                TalosExpiry=excluded.TalosExpiry, KubernetesExpiry=excluded.KubernetesExpiry
            WHERE excluded.Captured>Captured
            """, ct);
    }

    internal static Task<HealthHour[]> Read(Store db, int? id, CancellationToken ct)
    {
        var from = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 3600 * 3600 - 167 * 3600;
        var rows = db.Database.SqlQuery<HealthHour>($"SELECT * FROM HealthHours WHERE Hour >= {from} AND Hour <= {from + 167 * 3600}");
        if (id.HasValue) rows = rows.Where(x => x.JobId == id);
        return rows.OrderByDescending(x => x.Hour).ToArrayAsync(ct);
    }
}

public partial class ConsoleService
{
    internal async Task<HealthHour[]> HealthHistory(CancellationToken ct)
    {
        await using var db = await Authorized();
        return await FleetHealth.Read(db, null, ct);
    }
}
