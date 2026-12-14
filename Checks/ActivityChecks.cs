using System.Net;
using System.Text.Json;
using Manager;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

internal static class ActivityChecks
{
    internal static async Task Run(string root, Vault vault)
    {
        await using var services = new ServiceCollection().AddDbContextFactory<Store>(
            o => o.UseSqlite($"Data Source={root}/activity.db")).BuildServiceProvider();
        var factory = services.GetRequiredService<IDbContextFactory<Store>>();
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        await Alerts.Initialize(db);
        await IntegrationWorker.Initialize(db);
        await ManagerBackups.Initialize(db);
        var job = new Job
        {
            Name = "sample",
            Vip = "192.0.2.2",
            Status = "Running",
            Plan = new("sample", "192.0.2.2", new()),
            Error = "private-error",
            Step = "private-step"
        };
        db.Add(job);
        await db.SaveChangesAsync();
        var legacy = vault.Seal("alert-webhook", "https://receiver.example.invalid/private-url");
        await db.Database.ExecuteSqlAsync($"UPDATE NotificationSettings SET Endpoint={legacy}");
        await Audit.Initialize(db);
        await Audit.Initialize(db);
        await db.Database.OpenConnectionAsync();
        await db.Database.ExecuteSqlRawAsync("PRAGMA trusted_schema=OFF");
        Task<AlertInbox> Inbox() => Alerts.Inbox(db, default);
        Task Change(string status) => db.Database.ExecuteSqlAsync($"UPDATE Jobs SET Status={status} WHERE Id={job.Id}");
        await Change("Complete");
        if ((await Inbox()).Activity.Length != 0) throw new Exception("Legacy endpoint subscribed by default.");

        var rules = new AlertRules
        {
            ActivityDeployments = true,
            ActivityMaintenance = true,
            ActivityUpgrades = true,
            ActivityTeardown = true,
            ActivitySnapshots = true,
            ActivityIntegrations = true,
            ActivityGitOps = true
        };
        await Alerts.Save(db, vault, rules, 0, "", false, default, new());
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await Change("Running");
            await Change("Paused");
            await tx.RollbackAsync();
        }
        foreach (var status in new[] { "Cancelling", "Cancelled", "Running", "Complete", "Complete" }) await Change(status);
        var inbox = await Inbox();
        if (inbox.Alerts.Length != 0 || inbox.Open != 0 || inbox.Unread != 0 ||
            inbox.Activity is not [{ Code: "activity.deployment.completed", Delivery: "Pending" }])
            throw new Exception("Activity leaked into alerts or reported duplicate or uncommitted outcomes.");
        // Recover a staged database with both a pending delivery and an active job.
        db.Add(new Admin { Hash = "unused" });
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE Sso (Id INTEGER PRIMARY KEY, Protected TEXT NOT NULL)");
        await Change("Running");
        var restored = Path.Combine(root, "activity-restored.db");
        await db.Database.ExecuteSqlAsync($"VACUUM INTO {restored}");
        await RecoveryKit.Sanitize(restored, vault, "");
        await using (var copy = new Store(new DbContextOptionsBuilder<Store>().UseSqlite($"Data Source={restored}").Options))
        {
            if ((await Alerts.Inbox(copy, default)).HasWebhook ||
                await copy.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM WebhookQueue").SingleAsync() != 0 ||
                (await copy.Jobs.SingleAsync()).Status != "Paused")
                throw new Exception("Restored operations could replay activity.");
        }

        var receiver = new Receiver();
        using var client = new HttpClient(receiver);
        Task Dispatch() => AlertWebhook.Dispatch(factory, vault, client, default);
        await Dispatch();
        await db.Database.ExecuteSqlRawAsync("UPDATE WebhookQueue SET NextAttempt=0");
        await Dispatch();
        if (receiver.Keys.Count != 2 || receiver.Keys.Distinct().Count() != 1 ||
            (await Inbox()).Activity.Single().Delivery != "Delivered")
            throw new Exception("Activity retry lost its identity or delivery state.");

        foreach (var status in new[] { "Running", "Paused", "Maintaining", "Maintenance paused", "Complete",
            "Maintenance queued", "Maintaining", "Complete", "Upgrading", "Upgrade paused", "Complete",
            "Upgrading", "Complete", "Rolling back", "Complete", "Configuring", "Complete", "Destroying", "Teardown paused" })
            await Change(status);
        foreach (var (app, status) in new[] { ("metrics", "Installed"), ("flux-sync", "Paused"), ("argo-sync", "Installed") })
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO Integrations(JobId,App,Version,Status,Message,Changed,Settings)
                VALUES({job.Id},{app},'private-version','Running','private-message',1,'private-settings')
                """);
            await db.Database.ExecuteSqlAsync($"UPDATE Integrations SET Status={status} WHERE App={app}");
        }
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO EtcdCopies VALUES('private-stream',{job.Id},1,'private-key','Running'),
                ('private-stream',{job.Id},2,'private-object','Running')
            """);
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE EtcdCopies SET Result=CASE Stamp WHEN 1 THEN 'Verified' ELSE 'Failed or interrupted. private-reason' END
            """);
        var codes = (await Inbox()).Activity.Select(a => a.Code).Reverse();
        if (!codes.SequenceEqual(["activity.deployment.completed", "activity.deployment.paused", "activity.maintenance.paused",
            "activity.maintenance.completed", "activity.upgrade.paused", "activity.upgrade.completed", "activity.upgrade.rolled-back",
            "activity.maintenance.configured", "activity.teardown.paused", "activity.integration.installed", "activity.gitops.paused",
            "activity.gitops.installed", "activity.snapshot.verified", "activity.snapshot.unverified"]))
            throw new Exception("Incorrect worker activity, including possible success on discard.");
        await Alerts.Save(db, vault, rules with { ActivityGitOps = false }, 1, "", false, default, new());
        if ((await Inbox()).Activity.Count(a => a.Delivery == "Cancelled") != 2)
            throw new Exception("Opt-out did not cancel exactly the pending GitOps events.");
        await Alerts.Save(db, vault, rules, 2, "https://replacement.example.invalid/private-url", false, default, new());
        await Change("Destroying");
        await db.Database.ExecuteSqlAsync($"UPDATE Jobs SET Name='#destroyed-1', Status='Destroyed' WHERE Id={job.Id}");
        await Alerts.Clean(db, default);
        await Dispatch();
        if (receiver.Keys.Count != 3 || receiver.Last != "activity.teardown.completed")
            throw new Exception("Teardown was suppressed or old events were forwarded to a replacement.");
        await Alerts.Save(db, vault, rules, 3, "", true, default, new());
        await Change("Running");
        await Change("Paused");
        await Dispatch();
        if (receiver.Keys.Count != 3 || (await Inbox()).Activity[0].Delivery != "Off")
            throw new Exception("Offline activity should stay local.");
        Console.WriteLine("PASS activity opt-in, legacy settings, transactional worker outcomes, retry, cancellation, teardown and privacy");
    }

    private sealed class Receiver : HttpMessageHandler
    {
        internal List<string> Keys { get; } = [];
        internal string? Last;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = await request.Content!.ReadAsStringAsync(ct);
            using var document = JsonDocument.Parse(body);
            var message = document.RootElement;
            if (body.Contains("private") || message.GetProperty("action").GetString() != "activity" ||
                message.GetProperty("cluster").GetString() != "sample" || message.EnumerateObject().Count() != 5)
                throw new Exception("Activity payload exposed private details or omitted mandatory labels.");
            Keys.Add(request.Headers.GetValues("Idempotency-Key").Single());
            Last = message.GetProperty("rule").GetString();
            return new(Keys.Count == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Accepted);
        }
    }
}
