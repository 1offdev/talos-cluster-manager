using System.Net;
using System.Text.Json;
using Manager;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

static class AlertChecks
{
    public static async Task Run(string root)
    {
        await using var services = new ServiceCollection().AddDbContextFactory<Store>(
            o => o.UseSqlite($"Data Source={root}/alerts.db")).BuildServiceProvider();
        var factory = services.GetRequiredService<IDbContextFactory<Store>>();
        var vault = new Vault(new EphemeralDataProtectionProvider());
        var ct = CancellationToken.None;
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        await ObservationMonitor.Initialize(db);
        await IntegrationWorker.Initialize(db);
        db.Add(new Admin { Hash = "unused" });
        var job = new Job
        {
            Name = "example",
            Vip = "192.0.2.1",
            Status = "Complete",
            Plan = new("example", "192.0.2.1", new(), Groups: [new("batch", 1, 8, 32, 150)]),
            Nodes = [new("cp1", true), new("batch-1", false, Group: "batch")]
        };
        db.Add(job);
        await db.SaveChangesAsync();
        var current = await Alerts.Inbox(db, ct);
        if (current.LastScan != null || current.Alerts.Length != 0 || current.HasWebhook)
            throw new Exception("Unexpected alerts on a new installation.");
        var rules = new AlertRules { Inventory = false, Etcd = false };
        const string url = "https://alerts.example.invalid/token-private";
        foreach (var invalid in new[] { "http://invalid.example.com", "https://127.0.0.1", "https://localhost", "file:///test" })
            await Reject(() => Alerts.Save(db, vault, rules, 0, invalid, false, ct, new()));
        await Reject(() => Alerts.Save(db, vault, rules with { Samples = 0 }, 0, url, false, ct, new()));
        await Alerts.Save(db, vault, rules, 0, url, false, ct, new());
        await Reject(() => Alerts.Save(db, vault, rules, 0, url, false, ct, new()));
        if ((await Alerts.Settings(db, ct)).Endpoint!.Contains("token-private") ||
            JsonSerializer.Serialize(await Alerts.Inbox(db, ct)).Contains("token-private"))
            throw new Exception("Unprotected webhook.");
        await Reject(() => Alerts.Save(db, vault, rules with { Format = "Unknown" }, 1, url, false, ct, new()));
        var when = DateTime.UtcNow.AddMinutes(-5);
        var sample = new ClusterObservation(when, new(when, "Unavailable", [], null),
            null, null, null, null, null, null, null, null, null);
        await Alerts.EvaluateJob(db, job.Id, sample, ct);
        await Alerts.EvaluateJob(db, job.Id, sample, ct);
        if ((await Alerts.Inbox(db, ct)).Unread != 0) throw new Exception("Double-counted cached sample.");
        await using var reopened = await factory.CreateDbContextAsync();
        await ObservationMonitor.Initialize(reopened);
        await Alerts.EvaluateJob(reopened, job.Id, sample with { Checked = when.AddSeconds(30) }, ct);
        await Alerts.EvaluateJob(reopened, job.Id, sample with { Checked = when.AddSeconds(60) }, ct);
        var fired = await Alerts.Inbox(reopened, ct);
        if (fired.Unread != 1 || fired.Alerts.Single().Code != "api") throw new Exception("Lost streak or duplicate alert.");
        await Alerts.Acknowledge(reopened, fired.Alerts[0].Id, ct);
        var acknowledged = await Alerts.Inbox(reopened, ct);
        if (acknowledged.Unread != 0 || acknowledged.Alerts[0].Resolved != null) throw new Exception("Wrong acknowledgment.");
        var handler = new Endpoint();
        using var client = new HttpClient(handler);
        await AlertWebhook.Dispatch(factory, vault, client, ct);
        if ((await Alerts.Inbox(db, ct)).Alerts.Single().Delivery != "Pending") throw new Exception("Failed delivery marked successful.");
        await db.Database.ExecuteSqlRawAsync("UPDATE WebhookQueue SET NextAttempt=0");
        await AlertWebhook.Dispatch(factory, vault, client, ct);
        if (handler.Keys.Count != 2 || handler.Keys.Distinct().Count() != 1) throw new Exception("Lost retry identity.");
        await Alerts.EvaluateJob(db, job.Id, sample with
        {
            Checked = when.AddSeconds(90),
            Readiness = new(when.AddSeconds(90), "Ready", new() { ["cp1"] = "Ready", ["batch-1"] = "Ready" }, 2)
        }, ct);
        await AlertWebhook.Dispatch(factory, vault, client, ct);
        var resolved = (await Alerts.Inbox(db, ct)).Alerts.Single();
        if (resolved.Resolved == null || resolved.Delivery != "Delivered" || handler.Keys.Count != 3 || !handler.Resolved)
            throw new Exception("Missing resolution.");
        var measured = sample with
        {
            Hosts = new([], [new("vm", new DateTimeOffset(when).ToUnixTimeSeconds(), 95, null, null, null)]),
            TalosExpiry = when.AddDays(1)
        };
        var evaluated = Alerts.Evaluate(rules, measured, 2).ToDictionary(x => x.Code, x => x.Triggered);
        if (evaluated["cpu"] != true || evaluated["cert"] != true || evaluated["memory"] != null)
            throw new Exception("Unknown counter interpreted as healthy.");
        var rows = ClusterComparison.Rows(job, sample, job, null).ToArray();
        if (rows.Single(r => r.Label == "RAM (GiB)").Left != "36" ||
            rows.Single(r => r.Label == "Disk (GiB)").Right != "200")
            throw new Exception("Comparison ignored per-group capacity.");

        long revision = 1;
        foreach (var format in new[] { "Slack", "Teams" })
        {
            await Alerts.Save(db, vault, rules with { Format = format, Samples = 1 }, revision++, "", false, ct, new());
            var time = when.AddSeconds(100 + revision * 30);
            await Alerts.EvaluateJob(db, job.Id, sample with { Checked = time }, ct);
            await AlertWebhook.Dispatch(factory, vault, client, ct);
            using var message = JsonDocument.Parse(handler.Body);
            var rootElement = message.RootElement;
            var text = format == "Slack" ? rootElement.GetProperty("text").GetString() :
                rootElement.GetProperty("attachments")[0].GetProperty("content").GetProperty("body")[0].GetProperty("text").GetString();
            if (text == null || !text.Contains(job.Name) || !text.Contains("opened")) throw new Exception("Missing webhook content.");
            await Alerts.EvaluateJob(db, job.Id, sample with { Checked = time.AddSeconds(2), Readiness = new(time, "Ready", [], null) }, ct);
            await AlertWebhook.Dispatch(factory, vault, client, ct);
            if (!handler.Resolved) throw new Exception("Missing resolution for " + format);
        }
        await Alerts.Save(db, vault, rules with { Samples = 1 }, revision, "", true, ct, new());
        var scratch = new Scratch(root);
        var tools = new NoTools();
        var monitor = new ObservationMonitor(factory, tools, vault, scratch, new ClusterMonitor(factory, scratch, tools, vault));
        var worker = new MonitoringWorker(factory, monitor, vault, NullLogger<MonitoringWorker>.Instance);
        await worker.Scan(ct);
        var background = await Alerts.Inbox(db, ct);
        if (background.Unread != 1 || background.HasWebhook || background.Alerts[0].Delivery != "Off")
            throw new Exception("Background monitoring did not run without a browser.");
        var captured = DateTime.UtcNow.AddSeconds(1);
        await Alerts.EvaluateJob(db, job.Id, sample with { Checked = captured }, ct, true);
        var issue = (await Alerts.Inbox(db, ct)).Alerts.Single(a => a.Code == "integrations");
        if (issue.Resolved != null) throw new Exception("Integration issue hidden.");
        await Alerts.EvaluateJob(db, job.Id, sample with { Checked = captured.AddSeconds(1) }, ct, false);
        if ((await Alerts.Inbox(db, ct)).Alerts.Single(a => a.Id == issue.Id).Resolved == null)
            throw new Exception("Integration recovery not reported.");
        job.Status = "Destroyed";
        await db.SaveChangesAsync();
        await worker.Scan(ct);
        if ((await Alerts.Inbox(db, ct)).Unread != 0) throw new Exception("Destroyed cluster still alerting.");
        await WebhookAuthChecks.Run(db, vault);
        await ActivityChecks.Run(root, vault);
        await WebhookTlsChecks.Run();
        await CheckStream();
        Console.WriteLine("PASS background probes, durable alerts, webhook safety/retry, cluster comparison and streaming revocation");
    }

    private static async Task Reject(Func<Task> action)
    {
        try { await action(); }
        catch (SafeError) { return; }
        throw new Exception("Expected rejection.");
    }

    private static async Task CheckStream()
    {
        var lines = new List<string>();
        await Tools.ReadBounded(new StringReader("started\n" + new string('x', 9000) + "\nlast"), lines.Add, default);
        if (!lines.SequenceEqual(["started", "omitted", "last"])) throw new Exception("Unbounded stream.");
        using var ct = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var stream = new StreamSource();
        var count = 0;
        var auth = 0;
        await Reject(() => ObservationMonitor.Pump(stream, [], "", token =>
        {
            if (++auth == 2) throw new SafeError("Denied");
            return Task.CompletedTask;
        }, batch =>
        {
            if (JsonSerializer.Serialize(batch).Contains("secret-output") || batch[0].Category != "Timeout") throw new Exception("Stream disclosure.");
            count += batch.Length;
            return Task.CompletedTask;
        }, TimeSpan.FromMilliseconds(5), ct.Token));
        if (!stream.Stopped || count != 80 || auth != 2) throw new Exception("Unbounded or unrevoked stream.");
    }

    private sealed class StreamSource : IServiceStream
    {
        public bool Stopped;
        public async Task Follow(string[] args, string dir, Action<string> receive, CancellationToken ct)
        {
            try
            {
                for (int i = 0; i < 120; i++) receive("timeout secret-output");
                await Task.Delay(Timeout.Infinite, ct);
            }
            finally { Stopped = true; }
        }
    }

    private sealed class Endpoint : HttpMessageHandler
    {
        public List<string> Keys { get; } = [];
        public bool Resolved;
        public string Body = "";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var json = await request.Content!.ReadAsStringAsync(cancellationToken);
            if (json.Contains("token-private") || json.Contains("192.0.2.")) throw new Exception("Unnecessary webhook fields.");
            Keys.Add(request.Headers.GetValues("Idempotency-Key").Single());
            Body = json;
            Resolved = json.Contains("resolved");
            return new(Keys.Count == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Accepted);
        }
    }

    private sealed class NoTools : ITools
    {
        public Task<Result> Run(string tool, string[] args, CancellationToken ct, Dictionary<string, string>? env = null,
            string? cwd = null, int seconds = 120, string? input = null) => throw new Exception("Unexpected external contact.");
    }
}
