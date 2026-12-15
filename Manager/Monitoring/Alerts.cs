using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Manager;

public sealed record AlertRules
{
    public string Format { get; set; } = "JSON";
    public bool Api { get; set; } = true;
    public bool Nodes { get; set; } = true;
    public bool Etcd { get; set; } = true;
    public bool Services { get; set; } = true;
    public bool Integrations { get; set; } = true;
    public bool Workloads { get; set; } = true;
    public bool Inventory { get; set; } = true;
    public bool Certificates { get; set; } = true;
    public bool Utilization { get; set; } = true;
    public bool ActivityDeployments { get; set; }
    public bool ActivityMaintenance { get; set; }
    public bool ActivityUpgrades { get; set; }
    public bool ActivityTeardown { get; set; }
    public bool ActivityIntegrations { get; set; }
    public bool ActivityGitOps { get; set; }
    public bool ActivitySnapshots { get; set; }
    public int Cpu { get; set; } = 90;
    public int Memory { get; set; } = 90;
    public int Days { get; set; } = 30;
    public int Samples { get; set; } = 2;

    internal void Validate()
    {
        if (Format is not ("JSON" or "Slack" or "Teams")) throw new SafeError("Choose JSON, Slack or Teams.");
        if (Samples is < 1 or > 10 || Cpu is < 1 or > 100 || Memory is < 1 or > 100 || Days is < 1 or > 365)
            throw new SafeError("Use 1–10 consecutive checks, 1–100 percent and 1–365 days.");
    }
}

public record Notification(long Id, int JobId, string Code, string Summary, long Opened, long? Acknowledged, long? Resolved, string Delivery);
public record AlertInbox(AlertRules Rules, long Revision, bool HasWebhook, Notification[] Alerts, long? LastScan, int Unread, int Open, int Failed, string AuthMode = "None")
{
    public Notification[] Activity { get; init; } = [];
}
internal record AlertTotals(int Unread, int Open, int Failed);
internal record RuleRow(string Settings, long Revision, string? Endpoint);
internal record ScanRow(long Captured, string Streaks);
internal record Condition(string Code, string Summary, bool? Triggered);

internal static class Alerts
{
    internal static async Task Initialize(Store db)
    {
        await FleetHealth.Initialize(db);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE IF NOT EXISTS NotificationSettings (
                Id INTEGER PRIMARY KEY CHECK (Id=1), Settings TEXT NOT NULL, Revision INTEGER NOT NULL, Endpoint TEXT
            );
            INSERT OR IGNORE INTO NotificationSettings VALUES (1, json_object(), 0, NULL);
            CREATE TABLE IF NOT EXISTS MonitoringScans (
                JobId INTEGER PRIMARY KEY, Captured INTEGER NOT NULL, Streaks TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS Notifications (
                Id INTEGER PRIMARY KEY, JobId INTEGER NOT NULL, Code TEXT NOT NULL,
                Summary TEXT NOT NULL, Opened INTEGER NOT NULL, Acknowledged INTEGER, Resolved INTEGER
            );
            CREATE UNIQUE INDEX IF NOT EXISTS IX_OpenNotification ON Notifications(JobId, Code) WHERE Resolved IS NULL;
            CREATE INDEX IF NOT EXISTS IX_RecentActivity ON Notifications(Id) WHERE Code GLOB 'activity.*';
            CREATE TABLE IF NOT EXISTS WebhookQueue (
                Id INTEGER PRIMARY KEY AUTOINCREMENT, AlertId INTEGER NOT NULL REFERENCES Notifications(Id) ON DELETE CASCADE,
                Event TEXT NOT NULL, State TEXT NOT NULL DEFAULT 'Pending', Attempts INTEGER NOT NULL DEFAULT 0,
                NextAttempt INTEGER NOT NULL, UNIQUE (AlertId, Event)
            );
            """);
    }

    internal static Task<RuleRow> Settings(Store db, CancellationToken ct) =>
        db.Database.SqlQueryRaw<RuleRow>("SELECT Settings, Revision, Endpoint FROM NotificationSettings").SingleAsync(ct);

    internal static async Task<AlertInbox> Inbox(Store db, CancellationToken ct, Vault? vault = null)
    {
        var settings = await Settings(db, ct);
        var alerts = await db.Database.SqlQueryRaw<Notification>("""
            SELECT n.*, COALESCE((SELECT q.State FROM WebhookQueue q
                WHERE q.AlertId=n.Id ORDER BY q.Id DESC LIMIT 1),'Off') AS Delivery
            FROM Notifications n WHERE Code NOT GLOB 'activity.*' ORDER BY Resolved IS NULL DESC, Acknowledged IS NULL DESC, Id DESC LIMIT 150
            """).ToArrayAsync(ct);
        var activity = await db.Database.SqlQueryRaw<Notification>("""
            SELECT n.*, coalesce(q.State,'Off') AS Delivery FROM Notifications n
            LEFT JOIN WebhookQueue q ON q.AlertId=n.Id AND q.Event='activity'
            WHERE n.Code GLOB 'activity.*' ORDER BY n.Id DESC LIMIT 50
            """).ToArrayAsync(ct);
        var last = await db.Database.SqlQueryRaw<long?>("SELECT MAX(Captured) AS Value FROM MonitoringScans").SingleAsync(ct);
        var totals = await db.Database.SqlQueryRaw<AlertTotals>("""
            SELECT COUNT(*) FILTER (WHERE Resolved IS NULL AND Acknowledged IS NULL) AS Unread,
                   COUNT(*) FILTER (WHERE Resolved IS NULL) AS Open,
                   (SELECT COUNT(*) FROM WebhookQueue WHERE State='Failed') AS Failed
            FROM Notifications
            """).SingleAsync(ct);
        var mode = "None";
        if (vault != null && settings.Endpoint != null)
        {
            try { mode = WebhookDestination.Open(vault, settings.Endpoint).Credentials.Mode; }
            catch (System.Security.Cryptography.CryptographicException) { mode = "Unavailable"; }
        }
        return new(JsonSerializer.Deserialize<AlertRules>(settings.Settings)!, settings.Revision, settings.Endpoint != null, alerts, last,
            totals.Unread, totals.Open, totals.Failed, mode)
        { Activity = activity };
    }

    internal static async Task Save(Store db, Vault vault, AlertRules rules, long revision, string endpoint, bool clear, CancellationToken ct, WebhookCredentials credentials)
    {
        rules.Validate();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var saved = await Settings(db, ct);
        if (saved.Revision != revision) throw new SafeError("Alert settings changed in another session. Reopen the editor.");
        var target = clear ? null : WebhookDestination.Resolve(vault, saved, rules.Format, endpoint, credentials);
        var changed = await db.Database.ExecuteSqlAsync($"""
            UPDATE NotificationSettings SET Settings={JsonSerializer.Serialize(rules)}, Revision=Revision+1, Endpoint={target}
            WHERE Id=1 AND Revision={revision}
            """, ct);
        if (changed != 1) throw new SafeError("Alert settings changed in another session. Reopen the editor.");
        // Never forward a previous destination's pending messages to a replacement.
        if (target != saved.Endpoint || rules.Format != JsonSerializer.Deserialize<AlertRules>(saved.Settings)!.Format)
            await db.Database.ExecuteSqlRawAsync("UPDATE WebhookQueue SET State='Cancelled' WHERE State='Pending'", ct);
        await db.Database.ExecuteSqlRawAsync("UPDATE MonitoringScans SET Streaks=json_object()", ct);
        await tx.CommitAsync(ct);
    }

    internal static Condition[] Evaluate(AlertRules rules, ClusterObservation s, int expected)
    {
        var now = s.Checked;
        var readiness = s.Readiness;
        bool? High(Func<PerformancePoint, double?> read, int threshold)
        {
            var current = s.Hosts?.Counters.Where(c => c.Time >= now.AddMinutes(-2))
                .GroupBy(c => c.Machine).Select(g => read(g.MaxBy(p => p.At)!)).ToArray();
            if (current == null) return null;
            if (current.Any(v => v >= threshold)) return true;
            return current.Length == expected && current.All(v => v.HasValue) ? false : null;
        }
        DateTime?[] dates = [s.TalosExpiry, s.KubernetesExpiry];
        bool? renewal = dates.Any(d => d <= now.AddDays(rules.Days)) ? true : dates.All(d => d.HasValue) ? false : null;
        bool? pods = s.Pods == null ? null : s.Pods.Any(p => !p.Ready && p.State != "Succeeded") ? true :
            s.Pods.Length == 1000 ? null : false;

        // Unknown measurements retain existing incidents and interrupt pending streaks.
        return [
            new("monitor", "A background sample could not be collected", false),
            new("api", "Kubernetes API is unavailable or unready", rules.Api && readiness?.Api != "Ready"),
            new("nodes", "Expected nodes are missing or unready", !rules.Nodes ? false :
                readiness?.Reported == null ? null : readiness.Reported != expected || readiness.Ready != expected),
            new("etcd", "etcd status unavailable or members disagree", rules.Etcd && s.Etcd?.Converged != true),
            new("services", "Talos reports a service failure", !rules.Services ? false :
                s.Services?.Any(x => x.Health == "Fail" || x.State == "Failed")),
            new("pods", "At least one workload pod is unready", rules.Workloads ? pods : false),
            new("inventory", "vCenter VM inventory is incomplete or a VM is off", rules.Inventory &&
                (s.Hosts?.Machines.Length != expected || s.Hosts.Machines.Any(h => h.Power != "poweredOn"))),
            new("cert", "Client certificate renewal is due", rules.Certificates ? renewal : false),
            new("cpu", "VM CPU utilization reached its threshold", rules.Utilization ? High(c => c.Cpu, rules.Cpu) : false),
            new("memory", "VM memory utilization reached its threshold", rules.Utilization ? High(c => c.Memory, rules.Memory) : false)
        ];
    }

    internal static async Task EvaluateJob(Store db, int jobId, ClusterObservation? sample, CancellationToken ct, bool? integrationIssue = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId && j.Status == "Complete", ct);
        if (job == null) return;
        var timestamp = new DateTimeOffset(sample?.Checked ?? DateTime.UtcNow).ToUnixTimeSeconds();
        var previous = await db.Database.SqlQuery<ScanRow>(
            $"SELECT Captured, Streaks FROM MonitoringScans WHERE JobId={jobId}").SingleOrDefaultAsync(ct);
        if (previous != null && previous.Captured >= timestamp) return;
        var counts = previous != null && timestamp - previous.Captured < 180
            ? JsonSerializer.Deserialize<Dictionary<string, int>>(previous.Streaks)! : [];
        var settings = await Settings(db, ct);
        var rules = JsonSerializer.Deserialize<AlertRules>(settings.Settings)!;
        Condition[] conditions = sample == null ? [new("monitor", "A background sample could not be collected", true)] :
            Evaluate(rules, sample, job.Nodes.Count(n => !n.Removed && !n.Removing));
        conditions = [.. conditions, new("integrations", "Integration health or GitOps sync needs attention", rules.Integrations ? integrationIssue : false)];
        if (sample == null) counts = counts.Where(x => x.Key is "monitor" or "integrations").ToDictionary();
        var active = await db.Database.SqlQuery<string>(
            $"SELECT Code AS Value FROM Notifications WHERE JobId={jobId} AND Resolved IS NULL").ToArrayAsync(ct);
        foreach (var condition in conditions)
        {
            var code = condition.Code;
            if (condition.Triggered != true)
            {
                counts.Remove(code);
                if (condition.Triggered == null || !active.Contains(code)) continue;
                await db.Database.ExecuteSqlAsync($"""
                    UPDATE Notifications SET Resolved={timestamp} WHERE JobId={jobId} AND Code={code} AND Resolved IS NULL
                    """, ct);
            }
            else
            {
                counts[code] = Math.Min(rules.Samples, counts.GetValueOrDefault(code) + 1);
                if (counts[code] < rules.Samples || active.Contains(code)) continue;
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO Notifications (JobId,Code,Summary,Opened) VALUES ({jobId},{code},{condition.Summary},{timestamp})
                    """, ct);
            }
            if (settings.Endpoint == null) continue;
            var action = condition.Triggered == true ? "opened" : "resolved";
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO WebhookQueue (AlertId,Event,NextAttempt)
                SELECT Id,{action},{timestamp} FROM Notifications WHERE JobId={jobId} AND Code={code} ORDER BY Id DESC LIMIT 1
                """, ct);
        }
        await FleetHealth.Record(db, job, sample, timestamp, ct);
        var streaks = JsonSerializer.Serialize(counts);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO MonitoringScans (JobId, Captured, Streaks) VALUES ({jobId},{timestamp},{streaks})
            ON CONFLICT(JobId) DO UPDATE SET Captured=excluded.Captured, Streaks=excluded.Streaks
            """, ct);
        await tx.CommitAsync(ct);
    }

    internal static async Task Acknowledge(Store db, long id, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync($"""
            UPDATE Notifications SET Acknowledged={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}
            WHERE Id={id} AND Resolved IS NULL AND Acknowledged IS NULL
            """, ct);
    }

    internal static async Task Clean(Store db, CancellationToken ct)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        await FleetHealth.Clean(db, ct);
        await db.Database.ExecuteSqlAsync($"""
            UPDATE Notifications SET Resolved={now}
            WHERE Resolved IS NULL AND JobId IN (SELECT Id FROM Jobs WHERE Status='Destroyed')
            """, ct);
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE WebhookQueue SET State='Cancelled' WHERE State='Pending' AND Event<>'activity' AND AlertId IN
              (SELECT n.Id FROM Notifications n JOIN Jobs j ON j.Id=n.JobId WHERE j.Status='Destroyed')
            """, ct);
        await db.Database.ExecuteSqlAsync($"DELETE FROM Notifications WHERE Resolved < {now - 30 * 86400}", ct);
    }
}

public partial class ConsoleService
{
    public async Task<AlertInbox> Notifications(CancellationToken ct)
    {
        await using var db = await Authorized();
        return await Alerts.Inbox(db, ct, vault);
    }

    internal async Task SaveRules(AlertRules rules, long revision, string endpoint, bool clear, CancellationToken ct, WebhookCredentials credentials)
    {
        await using var db = await Authorized();
        await Alerts.Save(db, vault, rules, revision, endpoint, clear, ct, credentials);
    }

    internal async Task<string> TestWebhook(AlertRules rules, long revision, string endpoint, WebhookCredentials credentials, CancellationToken ct)
    {
        await using var db = await Authorized();
        var settings = await Alerts.Settings(db, ct);
        if (settings.Revision != revision) throw new SafeError("Alert settings changed in another session. Reopen the editor.");
        var target = WebhookDestination.Resolve(vault, settings, rules.Format, endpoint, credentials)
            ?? throw new SafeError("Enter an HTTPS webhook URL to test.");
        await Audit.Write(db, "admin", "Monitoring", "Requested webhook test");
        using var client = AlertWebhook.CreateClient();
        try
        {
            var result = await AlertWebhook.Test(client, WebhookDestination.Open(vault, target), rules.Format, ct, log);
            await Audit.Write(db, "admin", "Monitoring", "Webhook test accepted");
            return result;
        }
        catch (SafeError)
        {
            await Audit.Write(db, "admin", "Monitoring", "Webhook test failed");
            throw;
        }
    }

    public async Task Acknowledge(long id, CancellationToken ct)
    {
        await using var db = await Authorized();
        await Alerts.Acknowledge(db, id, ct);
    }
}
