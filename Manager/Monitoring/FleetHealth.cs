using Microsoft.EntityFrameworkCore;

namespace Manager;

internal sealed record HealthDetail(long Captured, bool Issue, string Reason, string Guidance);

public sealed record HealthHour(int JobId, long Hour, long Captured, int Good, int Issues, int Unknown,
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
        Job.Plan.KubernetesVersion != TalosEngine.Kubernetes && KubernetesTarget == null ? "No patch path in this build" :
        HasUpdate ? "Patch available" : "At TCM target versions";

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
        CREATE TABLE IF NOT EXISTS HealthDetails (
            JobId INTEGER NOT NULL, Captured INTEGER NOT NULL, Issue INTEGER NOT NULL,
            Reason TEXT NOT NULL, Guidance TEXT NOT NULL, PRIMARY KEY(JobId,Captured));
        CREATE INDEX IF NOT EXISTS IX_HealthDetails_Captured ON HealthDetails(Captured);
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

    // Only use expected inventory names and fixed status descriptions. API
    // responses and command output can contain credentials or arbitrary text.
    private static HealthDetail Explain(long stamp, bool failed, Node[] nodes, ClusterObservation? sample, bool known)
    {
        const string monitor = "Check the monitoring worker and cluster connectivity, then review the next check.";
        if (sample == null) return new(stamp, false, "No cluster observation was collected.", monitor);
        if (!known && sample.Stale) return new(stamp, false, "The cluster observation was stale.", monitor);

        static string Name(Node node) => node.Name.Length is > 0 and <= 64 &&
            node.Name.All(c => char.IsAsciiLetterOrDigit(c) || c == '-') ? node.Name : "Expected node";
        var reasons = new List<string>();
        var guidance = new List<string>();
        if (!known || sample.Readiness is not { } readiness)
        {
            reasons.Add(sample.Readiness == null ? "Kubernetes readiness unavailable." : "Kubernetes readiness was stale.");
            guidance.Add(monitor);
        }
        else
        {
            if (readiness.Api != "Ready")
            {
                reasons.Add(readiness.Api switch
                {
                    "Unavailable" => "Kubernetes API unavailable.",
                    "Not ready" => "Kubernetes API not ready.",
                    _ => "Kubernetes API readiness unknown."
                });
                guidance.Add("Check the API VIP on TCP 6443, kubeconfig validity and the API readiness endpoint.");
            }
            if (readiness.Reported == null)
            {
                reasons.Add("Kubernetes node list unavailable.");
                guidance.Add("Verify kubectl access and permission to list nodes.");
            }
            else
            {
                var before = reasons.Count;
                if (readiness.Reported != nodes.Length)
                    reasons.Add($"Kubernetes reported {readiness.Reported} nodes, expected {nodes.Length}.");
                if (nodes.Length == 0) reasons.Add("No active VM records to compare.");
                foreach (var node in nodes.Take(25))
                {
                    var status = readiness.Nodes.GetValueOrDefault(node.Name) switch
                    {
                        "Ready" => null,
                        "Not ready" => "not ready",
                        "Not found" => "not found",
                        "Role changed" => "role changed",
                        "Ambiguous" => "ambiguous IP mapping",
                        _ => "readiness unknown"
                    };
                    if (status != null) reasons.Add($"{Name(node)} · {status}.");
                }
                if (before != reasons.Count)
                    guidance.Add("Compare kubectl get nodes -o wide with VM addresses and roles. Inspect kubelet health on affected nodes.");
            }
        }

        if (sample.Etcd is not { Converged: true })
        {
            if (sample.Etcd is not { } etcd) reasons.Add("etcd status unavailable.");
            else
            {
                if (etcd.Members.Length != etcd.Expected)
                    reasons.Add($"etcd returned {etcd.Members.Length} of {etcd.Expected} expected responses.");
                foreach (var control in nodes.Where(n => n.Control).Take(3))
                {
                    var member = etcd.Members.FirstOrDefault(m => m.Machine == control.Name);
                    if (member == null) reasons.Add($"{Name(control)} · no etcd response.");
                    else if (member.Error) reasons.Add($"{Name(control)} · etcd reported an error.");
                    else if (member.Learner) reasons.Add($"{Name(control)} · etcd learner.");
                    else if (member.Applied > member.Index) reasons.Add($"{Name(control)} · inconsistent etcd indexes.");
                }
                if (etcd.Leader == null) reasons.Add("No agreed etcd leader.");
                if (etcd.Members.Select(m => m.Term).Distinct().Skip(1).Any()) reasons.Add("etcd terms disagree.");
            }
            guidance.Add("Verify Talos access on TCP 50000. Compare etcd status and membership across control planes.");
        }
        if (reasons.Count == 0) return new(stamp, failed, "Node readiness could not be reconciled.", monitor);
        return new(stamp, failed, string.Join(" ", reasons), string.Join(" ", guidance));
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
            nodes.Length > 0 && nodes.All(n => readiness.Nodes.GetValueOrDefault(n.Name) == "Ready") && sample!.Etcd?.Converged == true;
        var versions = sample is { Stale: false } ? Versions(job.Plan, nodes, sample.Machines) : "Unknown";
        static long? Timestamp(DateTime? expiry) => expiry.HasValue ? new DateTimeOffset(expiry.Value).ToUnixTimeSeconds() : null;
        var detail = good ? null : Explain(stamp, failed, nodes, sample, known);
        // Alert evaluation already owns the scan transaction. Standalone
        // callers need the same all-or-nothing outcome for counts and details.
        await using var tx = db.Database.CurrentTransaction == null ? await db.Database.BeginTransactionAsync(ct) : null;
        var changed = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO HealthHours(JobId, Hour, Captured, Good, Issues, Unknown, Versions, TalosExpiry, KubernetesExpiry)
            VALUES({job.Id},{stamp - stamp % 3600},{stamp},{(good ? 1 : 0)},{(failed ? 1 : 0)},
                   {(good || failed ? 0 : 1)},{versions},{Timestamp(sample?.TalosExpiry)},{Timestamp(sample?.KubernetesExpiry)})
            ON CONFLICT(JobId,Hour) DO UPDATE SET
                Captured=excluded.Captured, Good=Good+excluded.Good, Issues=Issues+excluded.Issues,
                Unknown=Unknown+excluded.Unknown, Versions=excluded.Versions,
                TalosExpiry=excluded.TalosExpiry, KubernetesExpiry=excluded.KubernetesExpiry
            WHERE excluded.Captured>Captured
            """, ct);
        if (changed == 1 && detail != null)
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO HealthDetails(JobId, Captured, Issue, Reason, Guidance)
                VALUES({job.Id},{stamp},{detail.Issue},{detail.Reason},{detail.Guidance})
                """, ct);
        if (tx != null) await tx.CommitAsync(ct);
    }

    private static long CurrentHour => DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 3600 * 3600;

    internal static Task<HealthDetail[]> Details(Store db, int jobId, long hour, CancellationToken ct)
    {
        var current = CurrentHour;
        if (hour % 3600 != 0 || hour < current - 167 * 3600 || hour > current)
            return Task.FromResult(Array.Empty<HealthDetail>());
        // At most one accepted timestamp per second in this one-hour range.
        return db.Database.SqlQuery<HealthDetail>($"""
            SELECT Captured, Issue, Reason, Guidance FROM HealthDetails
            WHERE JobId={jobId} AND Captured >= {hour} AND Captured < {hour + 3600}
            ORDER BY Captured DESC
            """).ToArrayAsync(ct);
    }

    internal static Task Clean(Store db, CancellationToken ct)
    {
        var firstHour = CurrentHour - 167 * 3600;
        return db.Database.ExecuteSqlAsync($"""
            DELETE FROM HealthDetails WHERE Captured < {firstHour};
            DELETE FROM HealthHours WHERE Hour < {firstHour};
            """, ct);
    }

    internal static Task<HealthHour[]> Read(Store db, int? id, CancellationToken ct)
    {
        var from = CurrentHour - 167 * 3600;
        var rows = db.Database.SqlQuery<HealthHour>($"SELECT * FROM HealthHours WHERE Hour >= {from} AND Hour <= {from + 167 * 3600}");
        if (id.HasValue) rows = rows.Where(x => x.JobId == id);
        return rows.OrderByDescending(x => x.Hour).ToArrayAsync(ct);
    }
}

public partial class ConsoleService
{
    internal async Task<HealthDetail[]> HealthDetails(int jobId, long hour, CancellationToken ct)
    {
        await using var db = await Authorized();
        return await FleetHealth.Details(db, jobId, hour, ct);
    }

    internal async Task<HealthHour[]> HealthHistory(CancellationToken ct)
    {
        await using var db = await Authorized();
        return await FleetHealth.Read(db, null, ct);
    }
}
