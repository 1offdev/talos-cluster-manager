using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Manager;

// Construct each section from a fixed set of fields. Do not serialize entities,
// free-form text, identifiers, exception messages, secrets or command output.
internal static class SupportBundle
{
    internal static async Task<IResult> Download(int id, HttpContext http, Store db, Sessions sessions, CancellationToken ct)
    {
        if (!sessions.Valid(http.User)) return Results.Forbid();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var job = await db.Jobs.AsNoTracking().Where(j => j.Id == id)
            .Select(j => new Job
            {
                Id = j.Id,
                Name = "",
                Vip = "",
                Intent = j.Intent,
                Resources = j.Resources,
                Updated = j.Updated,
                Status = j.Status,
                Importing = j.Importing,
                Error = j.Error,
                BootstrapStarted = j.BootstrapStarted,
                BootstrapConfirmed = j.BootstrapConfirmed,
                HasKubeconfig = j.Kubeconfig != null,
                HasTalosconfig = j.Talosconfig != null
            }).SingleOrDefaultAsync(ct);
        if (job == null) return Results.NotFound();
        var content = await Build(db, job, ct);
        await Audit.Write(db, "admin", "Download", "Issued support bundle", id);
        await tx.CommitAsync(ct);
        return Results.File(content, "application/zip", "manager-diagnostics.zip");
    }

    private sealed record AlertCount(string Code, int Total, int Open);
    private sealed record EventCount(string Category, int Total);

    internal static async Task<byte[]> Build(Store db, Job job, CancellationToken ct)
    {
        var plan = job.Plan;
        var tools = Toolchain.Current;
        var hours = await FleetHealth.Read(db, job.Id, ct);
        var alerts = await db.Database.SqlQuery<AlertCount>($"""
            SELECT Code, COUNT(*) AS Total, SUM(Resolved IS NULL) AS Open FROM Notifications
            WHERE JobId={job.Id} AND Code NOT GLOB 'activity.*' GROUP BY Code
            """).ToListAsync(ct);
        var events = await db.AuditEvents.Where(e => e.JobId == job.Id)
            .GroupBy(e => e.Category).Select(g => new EventCount(g.Key, g.Count())).ToListAsync(ct);
        var copies = await db.Database.SqlQuery<long>($"""
            SELECT Stamp AS Value FROM EtcdCopies WHERE JobId={job.Id} AND Result='Verified'
            ORDER BY Stamp DESC LIMIT 1
            """).ToArrayAsync(ct);
        var nodes = job.Nodes.Where(n => !n.Removed).ToArray();
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
        {
            void Entry(string name, object data)
            {
                using var stream = zip.CreateEntry(name + ".json").Open();
                JsonSerializer.Serialize(stream, data, JsonSerializerOptions.Web);
            }
            Entry("manager", new
            {
                Format = 1,
                GeneratedUtc = DateTimeOffset.UtcNow,
                Runtime = RuntimeInformation.FrameworkDescription,
                tools.Platform,
                tools.Bundled,
                tools.Ready,
                Tools = tools.Pins.Select(p => new { p.Name, p.Version, Verified = tools.Verified(p.Name) })
            });
            Entry("deployment", new
            {
                Status = KnownStatus(job.Status),
                UpdatedUtc = DateTime.SpecifyKind(job.Updated, DateTimeKind.Utc),
                ImportUnconfirmed = job.Importing != null,
                ImportAccessDenied = job.Importing != null && job.Error?.StartsWith("vCenter denied", StringComparison.Ordinal) == true,
                MissingImportPrivileges = job.Importing == null ? [] : ImportAccess.KnownIds(job.Error),
                job.BootstrapStarted,
                job.BootstrapConfirmed,
                job.HasKubeconfig,
                job.HasTalosconfig,
                plan.Imported,
                Talos = !plan.Imported && Release.Supported.Any(r => r.Version == plan.TalosVersion) ? plan.TalosVersion : null,
                Kubernetes = !plan.Imported && Release.Kubernetes.Contains(plan.KubernetesVersion) ? plan.KubernetesVersion : null,
                plan.ControlCount,
                plan.TotalWorkers,
                plan.ScheduleControls,
                plan.SeparateControls,
                Maintenance = plan.Maintenance?.Action.ToString(),
                Phase = plan.Maintenance?.Phase.ToString(),
                RecordedControlPlanes = nodes.Count(n => n.Control && n.Id != null),
                RecordedWorkers = nodes.Count(n => !n.Control && n.Id != null),
                WithAddress = nodes.Count(n => n.Ip != null),
                PendingRemoval = nodes.Count(n => n.Removing),
                LatestVerifiedEtcdUtc = copies.Length > 0 ? DateTimeOffset.FromUnixTimeSeconds(copies[0]) : (DateTimeOffset?)null
            });
            Entry("health", hours.Select(h => new
            {
                HourUtc = h.Time,
                h.Good,
                h.Issues,
                h.Unknown,
                Versions = h.Versions is "Match" or "Drift" or "Read-only" ? h.Versions : "Unknown"
            }));
            Entry("events", new
            {
                Alerts = alerts.Where(a => a.Code is "api" or "nodes" or "etcd" or "services" or "pods" or "inventory"
                    or "cert" or "cpu" or "memory" or "monitor" or "integrations"),
                Activity = events.Where(e => e.Category is "Approval" or "Backup" or "Download" or "Integration" or "Lifecycle" or "Monitoring")
            });
        }
        return buffer.ToArray();
    }

    private static string KnownStatus(string value) => value is "Queued" or "Running" or "Complete" or "Paused"
        or "Cancelling" or "Cancelled" or "Destroyed" or "Destroying" or "Teardown paused" or "Teardown queued"
        or "Upgrade queued" or "Upgrade paused" or "Upgrading" or "Rollback queued" or "Rolling back" or "Rollback paused"
        or "Maintaining" or "Maintenance queued" or "Maintenance paused" or "Config queued" or "Configuring" or "Config paused"
        or "Stopping teardown" or "Stopping upgrade" or "Stopping rollback" or "Stopping maintenance" ? value : "Unknown";
}
