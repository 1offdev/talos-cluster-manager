using Microsoft.EntityFrameworkCore;

namespace Manager;

internal record BackgroundActivity(int JobId, string Cluster, string Status, string Description, bool Integration = false, bool Backup = false)
{
    internal string Link => Backup ? "/backups" : $"/?job={JobId}" + (Integration ? "&view=Integrations" : "");

    internal static readonly string[] ActiveStates =
    [
        "Queued", "Running", "Cancelling", "Config queued", "Configuring",
        "Teardown queued", "Destroying", "Stopping teardown",
        "Upgrade queued", "Upgrading", "Stopping upgrade",
        "Rollback queued", "Rolling back", "Stopping rollback",
        "Maintenance queued", "Maintaining", "Stopping maintenance"
    ];
}

public partial class ConsoleService
{
    private record ActiveInstall(int JobId, string Cluster, string Status, string App);

    internal async Task<BackgroundActivity[]> Activity(CancellationToken ct, BackupWorker? backups = null, EtcdSnapshots? snapshots = null)
    {
        var user = await Principal();
        if (!sessions.Authenticated(user)) throw new SafeError("Session expired.");
        await using var db = await factory.CreateDbContextAsync(ct);
        var administrator = sessions.Valid(user);
        var clusterAdmin = sessions.ClusterAdmin(user);
        var current = db.Current(user);
        var visible = db.Visible(user, sessions);
        var jobs = db.Jobs.Where(j => BackgroundActivity.ActiveStates.Contains(j.Status));
        if (!administrator)
            jobs = jobs.Where(j => clusterAdmin && current.Any(a => a.ClusterAdmin) || visible.Any(g => g.JobId == j.Id));

        var items = await jobs.OrderBy(j => j.Id)
            .Select(j => new BackgroundActivity(j.Id, j.Name, j.Status, j.Step, false)).ToListAsync(ct);

        // Integration management is restricted to the original administrator.
        if (administrator)
        {
            if (snapshots?.CapturingCluster is { } name)
                items.Add(new(0, name, "Running", "etcd snapshot", Backup: true));
            if (backups?.Verifying == true)
                items.Add(new(0, "Manager", "Running", "Database restore check", Backup: true));
            if (backups?.Operating == true)
                items.Add(new(0, "Manager", "Running", "Litestream maintenance", Backup: true));

            var publications = await db.Database.SqlQuery<ActiveInstall>($"""
                SELECT p.JobId, j.Name AS Cluster, p.State AS Status, p.App
                FROM GitPublications p JOIN Jobs j ON j.Id = p.JobId
                WHERE p.State IN ('Queued','Running')
                """).ToArrayAsync(ct);
            foreach (var item in publications)
                items.Add(new(item.JobId, item.Cluster, item.Status, $"GitOps draft pull request · {item.App}", true));

            var installs = await db.Database.SqlQuery<ActiveInstall>($"""
                SELECT i.JobId, j.Name AS Cluster, i.Status, i.App
                FROM Integrations i JOIN Jobs j ON j.Id = i.JobId
                WHERE i.Status IN ('Queued','Running') ORDER BY i.Changed, i.JobId
                """).ToArrayAsync(ct);
            foreach (var install in installs)
            {
                var label = AddOn.Catalog.FirstOrDefault(a => a.Id == install.App)?.Label ?? "Integration";
                var action = install.App.EndsWith("-sync", StringComparison.Ordinal) ? "sync setup" : "installation";
                items.Add(new(install.JobId, install.Cluster, install.Status, $"{label} {action}", true));
            }
        }
        if (!sessions.Authenticated(user)) throw new SafeError("Session expired.");
        return items.ToArray();
    }
}
