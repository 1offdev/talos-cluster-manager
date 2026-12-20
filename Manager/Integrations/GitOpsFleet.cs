using Microsoft.EntityFrameworkCore;

namespace Manager;

public record GitOpsObservation(string Controller, IntegrationHealth Health, IntegrationHealth? Sync)
{
    public bool NeedsAttention => Problem(Health) || (Sync != null && Problem(Sync));
    private static bool Problem(IntegrationHealth sample) =>
        sample.Stale || (sample.State != "Not detected" && sample.NeedsAttention);
}

public record GitOpsFleetResult(GitOpsFleetRow[] Rows, bool Truncated,
    Dictionary<int, GitOpsObservation[]> Observations)
{
    public GitOpsObservation? Observed(int job, string controller) =>
        Observations.GetValueOrDefault(job)?.FirstOrDefault(o => o.Controller == controller);
}
public record GitOpsFleetRow(int JobId, string Cluster, string ClusterStatus, string Controller,
    IntegrationState? Installation, IntegrationState? Sync);

public partial class ConsoleService
{
    public async Task<GitOpsFleetResult> GitOpsFleet(CancellationToken ct = default)
    {
        await using var db = await Authorized();
        return await ReadGitOpsFleet(db, observations, ct);
    }

    private record ControllerPair(int JobId, string Cluster, string ClusterStatus, string Controller,
        string? InstallVersion, string? InstallStatus, long? InstallChanged,
        string? SyncVersion, string? SyncStatus, long? SyncChanged);

    internal static async Task<GitOpsFleetResult> ReadGitOpsFleet(Store db, ObservationMonitor monitor, CancellationToken ct)
    {
        const int limit = 200;
        // Pair records before limiting, including incomplete pairs after a restore.
        // Settings and free-form worker messages stay out of the fleet projection.
        var pairs = await db.Database.SqlQuery<ControllerPair>($"""
            SELECT j.Id AS JobId, j.Name AS Cluster, j.Status AS ClusterStatus, c.Controller,
                   i.Version AS InstallVersion, i.Status AS InstallStatus, i.Changed AS InstallChanged,
                   s.Version AS SyncVersion, s.Status AS SyncStatus, s.Changed AS SyncChanged
            FROM Jobs j CROSS JOIN (SELECT 'argo' AS Controller UNION ALL SELECT 'flux') c
            LEFT JOIN Integrations i ON i.JobId = j.Id AND i.App = c.Controller
            LEFT JOIN Integrations s ON s.JobId = j.Id AND s.App = c.Controller || '-sync'
            WHERE j.Status <> 'Destroyed' AND (i.JobId IS NOT NULL OR s.JobId IS NOT NULL)
            ORDER BY max(coalesce(i.Changed, 0), coalesce(s.Changed, 0)) DESC, j.Id DESC, c.Controller
            LIMIT {limit + 1}
            """).ToArrayAsync(ct);

        GitOpsFleetRow Row(ControllerPair pair)
        {
            IntegrationState? Entry(string app, string? version, string? status, long? changed)
            {
                if (status == null || version == null || changed == null) return null;
                var entry = new IntegrationState(app, version, status, "", changed.Value);
                return pair.ClusterStatus == "Complete"
                    ? entry with { Health = monitor.LatestIntegration(pair.JobId, entry) }
                    : entry;
            }
            return new(pair.JobId, pair.Cluster, pair.ClusterStatus, pair.Controller,
                Entry(pair.Controller, pair.InstallVersion, pair.InstallStatus, pair.InstallChanged),
                Entry(pair.Controller + "-sync", pair.SyncVersion, pair.SyncStatus, pair.SyncChanged));
        }

        var active = await db.Jobs.Where(j => j.Status == "Complete").Select(j => j.Id).ToArrayAsync(ct);
        var observations = active.ToDictionary(id => id, monitor.ImportedGitOps);
        return new(pairs.Take(limit).Select(Row).ToArray(), pairs.Length > limit, observations);
    }
}
