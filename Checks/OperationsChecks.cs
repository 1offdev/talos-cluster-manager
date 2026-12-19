using System.IO.Compression;
using System.Text.Json;
using Manager;
using Microsoft.EntityFrameworkCore;

internal static class OperationsChecks
{
    internal static async Task Run(string root)
    {
        using var releases = JsonDocument.Parse("""
            [
              {"tag_name":"v0.2.0-preview.10","prerelease":true,"draft":false},
              {"tag_name":"v0.2.0-preview.9","prerelease":true,"draft":false},
              {"tag_name":"v0.1.0","prerelease":false,"draft":false},
              {"tag_name":"v0.3.0","prerelease":false,"draft":true},
              {"tag_name":"v1.0.0-rc1","prerelease":true,"draft":false}
            ]
            """);
        if (ReleaseSource.Sources.Single(x => x.Id == "manager").Select(releases.RootElement)?.Version != "0.2.0-preview.10" ||
            ReleaseSource.Sources.Single(x => x.Id == "flux").Select(releases.RootElement)?.Version != "0.1.0" ||
            ReleaseSource.Compare("0.2.0-preview.10", "0.2.0") != "Newer release" ||
            ReleaseSource.Compare(null, "0.1.0") != "Source build" || ReleaseSource.Compare("0.1.0", null) != "Unavailable")
            throw new Exception("Incorrect upstream release selection");
        using var stable = JsonDocument.Parse("""{"tag_name":"v1.37.4","draft":false,"prerelease":false}""");
        using var preview = JsonDocument.Parse("""{"tag_name":"v1.38.0","draft":false,"prerelease":true}""");
        foreach (var pin in Toolchain.Current.Pins)
        {
            var source = ReleaseSource.Tools.Single(s => s.Id == pin.Name);
            if (source.Current != pin.Version || source.Select(stable.RootElement)?.Version != "1.37.4" ||
                source.Select(preview.RootElement) != null || !source.Path.EndsWith("/releases/latest"))
                throw new Exception("CLI comparison must use the approved pin and a stable release.");
        }
        using var charts = JsonDocument.Parse("""
            [
              {"tag_name":"argo-workflows-99.0.0","prerelease":false,"draft":false},
              {"tag_name":"argo-cd-10.20.12","prerelease":false,"draft":false,"html_url":"https://github.com/argoproj/argo-helm/releases/tag/argo-cd-10.20.12"},
              {"tag_name":"argo-cd-10.20.9","prerelease":false,"draft":false},
              {"tag_name":"argo-cd-11.0.0","prerelease":true,"draft":false},
              {"tag_name":"v2.0.0","prerelease":false,"draft":false,"html_url":"https://example.invalid/other"}
            ]
            """);
        var argo = ReleaseSource.Sources.Single(x => x.Id == "argo").Select(charts.RootElement);
        var flux = ReleaseSource.Sources.Single(x => x.Id == "flux").Select(charts.RootElement);
        if (argo != new UpstreamRelease("10.20.12", "https://github.com/argoproj/argo-helm/releases/tag/argo-cd-10.20.12") ||
            flux?.Page != "https://github.com/fluxcd/flux2/releases/tag/v2.0.0")
            throw new Exception("Release links must follow the winning tag in the configured project.");
        var options = new DbContextOptionsBuilder<Store>().UseSqlite($"Data Source={root}/operations.db").Options;
        await using var db = new Store(options);
        await db.Database.EnsureCreatedAsync();
        await ManagerBackups.Initialize(db);
        await IntegrationWorker.Initialize(db);
        await Alerts.Initialize(db);
        await db.Database.ExecuteSqlRawAsync("DROP TABLE AuditEvents");
        await Audit.Initialize(db);
        await Audit.Initialize(db);
        var plan = new Plan("private-name", "192.0.2.7", new(), VCenter: "https://private.example.invalid/",
            TalosVersion: "v1.14.7", KubernetesVersion: "1.37.0", ControlCount: 1, WorkerCount: 0);
        var node = new Node("private-machine", true, "vm-99", "192.0.2.9");
        var job = new Job
        {
            Name = plan.Name,
            Vip = plan.Vip,
            Plan = plan,
            Nodes = [node],
            Kubeconfig = "sensitive-value",
            Journal = """["sensitive-value"]""",
            Error = "sensitive-value"
        };
        db.Add(job);
        await db.SaveChangesAsync();
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO Integrations(JobId,App,Version,Status,Message,Changed) VALUES
                    ({job.Id},'flux','2.9.0','Installed','',0), ({job.Id},'argo','1.0.0','Paused','',0)
                """);
            if (await ConsoleService.ReadInstallations(db, default) is not
                [{ App: "flux", Cluster: "private-name", Version: "2.9.0" }])
                throw new Exception("Installation count must include only successful recorded installations.");
            await db.Database.ExecuteSqlAsync($"UPDATE Jobs SET Status='Destroyed' WHERE Id={job.Id}");
            if ((await ConsoleService.ReadInstallations(db, default)).Length != 0)
                throw new Exception("Destroyed clusters must be excluded from software inventory.");
            await Audit.Write(db, "operator", "Approval", "Destroy", job.Id);
            await tx.RollbackAsync();
        }
        await Audit.Write(db, "operator", "Approval", "Retry", job.Id);
        job.Status = "Complete";
        await db.SaveChangesAsync();
        var rows = await Audit.Search(db, null, null, null, job.Id, null, 10, default);
        if (rows is not [{ Actor: "system:jobs", Action: "Queued → Complete" }, { Actor: "operator", Action: "Retry" }])
            throw new Exception("Audit attribution or rollback failed");
        if (await Audit.Search(db, "operator", "Approval", "RETRY", job.Id, rows[0].Id, 1, default) is not [{ Action: "Retry" }])
            throw new Exception("Audit cursor/filter failed");
        if ((await Audit.Search(db, null, null, "%", null, null, 10, default)).Length != 0)
            throw new Exception("Audit search interpreted a wildcard");
        var date = DateTimeOffset.FromUnixTimeSeconds(rows[0].Stamp).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var search = new AuditFilter(null, null, null, job.Id, null, date, date);
        if ((await search.Read(db, 20, default)).Length == 0 ||
            (await (search with { From = "2000-01-01", Through = "2000-01-01" }).Read(db, 20, default)).Length > 0)
            throw new Exception("UTC date scope mismatch");
        var machine = new KubeMachine(node.Name, "node", "", "", "v1.37.0", "Talos Linux v1.14.7", "amd64", false, []);
        if (FleetHealth.Versions(plan, [node], [machine]) != "Match" ||
            FleetHealth.Versions(plan, [node], [machine with { Version = "v1.37.1" }]) != "Drift" ||
            FleetHealth.Versions(plan, [node], [machine with { OperatingSystem = "linux" }]) != "Unknown" ||
            FleetHealth.Versions(plan with { Imported = true }, [node], [machine]) != "Read-only")
            throw new Exception("Incorrect node compliance");
        var now = DateTime.UtcNow;
        var stamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 3600 * 3600;
        var sample = new ClusterObservation(now, new(now, "Ready", new() { [node.Name] = "Ready" }, 1),
            null, null, new([new(node.Name, "1", "1", 12, 1, 12, false, false)], 1), null, null, null,
            [machine], now.AddDays(10), now.AddDays(100));
        await FleetHealth.Record(db, job, sample, stamp, default);
        await FleetHealth.Record(db, job, null, stamp, default);
        await FleetHealth.Record(db, job, null, stamp + 1, default);
        await FleetHealth.Record(db, job, sample with { Readiness = new(now, "Unavailable", [], null) }, stamp + 2, default);
        var history = await FleetHealth.Read(db, job.Id, default);
        if (FleetReview.For(job, history) is not { Good: 1, Issues: 1, Unknown: 1, TalosTarget: "v1.14.8", KubernetesTarget: "1.37.1" })
            throw new Exception("Health counts or upgrade path incorrect");
        await CheckDetails(db, job, sample, stamp);
        const string fault = """{"Fault":{"Detail":{"Fault":{"privilegeId":"VApp.Import","missingPrivileges":[{"privilegeIds":["Network.Assign","private-value"]}]}}}}""";
        var failure = ImportAccess.Failure(fault);
        if (failure == null || !failure.Contains("VApp.Import") || !failure.Contains("Network.Assign") || failure.Contains("private") ||
            !ImportAccess.RecentPrivileges("""{"tasks":[{"state":"error","error":""" + fault + "}]}").SequenceEqual(["Network.Assign", "VApp.Import"]) ||
            ImportAccess.Failure("open private-path: permission denied")?.Contains("manager host") != true)
            throw new Exception("Unsafe import diagnostics.");
        job.Importing = node.Name;
        job.Error = failure + " sensitive-value";
        var data = await SupportBundle.Build(db, job, default);
        using var zip = new ZipArchive(new MemoryStream(data));
        if (zip.Entries.Count != 4) throw new Exception("Missing diagnostics");
        foreach (var file in zip.Entries)
        {
            using var reader = new StreamReader(file.Open());
            var text = await reader.ReadToEndAsync();
            using var json = JsonDocument.Parse(text);
            if (file.Name == "deployment.json" && (!json.RootElement.GetProperty("importAccessDenied").GetBoolean() ||
                json.RootElement.GetProperty("missingImportPrivileges").GetArrayLength() != 2))
                throw new Exception("Missing import diagnostics.");
            if (new[] { "private", "operator", "sensitive", "192.0.2", "vm-99" }.Any(x => text.Contains(x, StringComparison.OrdinalIgnoreCase)))
                throw new Exception("Sensitive data in diagnostics");
        }
        Console.WriteLine("PASS audit migration, rollback, attribution, search, version drift, hourly sample counts and diagnostic ZIP redaction");
    }

    private static async Task CheckDetails(Store db, Job job, ClusterObservation sample, long hour)
    {
        Task<HealthDetail[]> Read() => FleetHealth.Details(db, job.Id, hour, default);
        var node = job.Nodes.Single();
        var now = sample.Checked;
        var initial = await Read();
        if (initial is not [{ Issue: true }, { Issue: false }] || initial[0].Captured != hour + 2 ||
            !initial[0].Reason.Contains("API unavailable") || !initial[0].Guidance.Contains("6443") ||
            !initial[1].Reason.Contains("No cluster observation"))
            throw new Exception("Duplicate sample or missing API detail.");

        // Older installations have counts without any per-check evidence.
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO HealthHours(JobId,Hour,Captured,Good,Issues,Unknown,Versions)
            VALUES({job.Id},{hour - 3600},{hour - 3600},0,1,2,'Unknown')
            """);
        await FleetHealth.Initialize(db);
        if ((await FleetHealth.Details(db, job.Id, hour - 3600, default)).Length != 0 ||
            (await FleetHealth.Details(db, job.Id + 1, hour, default)).Length != 0 ||
            (await FleetHealth.Details(db, job.Id, hour + 1, default)).Length != 0)
            throw new Exception("Health details crossed an hour, job or historical evidence boundary.");

        var problem = sample with
        {
            Readiness = new(now, "Not ready", new() { [node.Name] = "Role changed" }, 2),
            Etcd = new([new(node.Name, "1", "sensitive-value", 5, 1, 5, false, true)], 1)
        };
        await FleetHealth.Record(db, job, problem, hour + 3, default);
        await FleetHealth.Record(db, job, null, hour + 3, default);
        await FleetHealth.Record(db, job, null, hour + 1, default);
        await FleetHealth.Record(db, job, sample with { Etcd = null }, hour + 4, default);
        await FleetHealth.Record(db, job, sample with { Checked = now.AddMinutes(-2) }, hour + 5, default);
        await FleetHealth.Record(db, job, sample with
        {
            Readiness = new(now, "sensitive-value", new() { [node.Name] = "sensitive-value", ["unexpected-secret"] = "Ready" }, 1)
        }, hour + 6, default);
        var details = await Read();
        if (details.Length != 6 || details.Any(d => d.Guidance.Length == 0 || d.ToString().Contains("sensitive-value") ||
            d.ToString().Contains("unexpected-secret") || d.ToString().Contains("192.0.2.")) ||
            !details[1].Reason.Contains("stale") || details[1].Issue ||
            !details[2].Reason.Contains("etcd status unavailable") || details[2].Issue ||
            !details[3].Issue || !details[3].Reason.Contains(node.Name + " · role changed") ||
            !details[3].Reason.Contains("etcd reported an error") || !details[3].Reason.Contains("API not ready") ||
            !details[3].Guidance.Contains("50000") || !details[3].Guidance.Contains("kubectl"))
            throw new Exception("Combined health detail, freshness or sanitized guidance was incorrect.");

        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER RejectDetail BEFORE INSERT ON HealthDetails
            BEGIN SELECT RAISE(ABORT, 'test rollback'); END;
            """);
        try
        {
            await FleetHealth.Record(db, job, problem, hour + 7, default);
            throw new Exception("Health detail failure was ignored.");
        }
        catch (Microsoft.Data.Sqlite.SqliteException e) when (e.SqliteErrorCode == 19) { }
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER RejectDetail");
        await using (var tx = await db.Database.BeginTransactionAsync())
        {
            await FleetHealth.Record(db, job, problem, hour + 7, default);
            await tx.RollbackAsync();
        }
        var current = (await FleetHealth.Read(db, job.Id, default)).Single(x => x.Hour == hour);
        if (current.Captured != hour + 6 || current.Issues + current.Unknown != details.Length ||
            !(await Read()).SequenceEqual(details))
            throw new Exception("Counts and health details diverged after rollback.");

        var expired = hour - 168 * 3600;
        await FleetHealth.Record(db, job, problem, expired, default);
        if ((await FleetHealth.Details(db, job.Id, expired, default)).Length != 0)
            throw new Exception("Expired detail returned before cleanup.");
        await Alerts.Clean(db, default);
        if (await db.Database.SqlQuery<int>($"""
            SELECT 1 AS Value FROM HealthDetails WHERE Captured={expired}
            UNION ALL SELECT 1 FROM HealthHours WHERE Hour={expired}
            """).AnyAsync() || !(await Read()).SequenceEqual(details))
            throw new Exception("Incorrect health evidence retention.");
        Console.WriteLine("PASS health detail isolation, multiple reasons, redaction, duplicate protection, atomic rollback and retention");
    }
}
