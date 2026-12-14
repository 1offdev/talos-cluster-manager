using Manager;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Security.Cryptography;
using System.Text.Json;

internal static class BackupChecks
{
    private static void Reject(Action action)
    {
        try { action(); throw new Exception("Unsafe input accepted"); }
        catch (SafeError) { }
    }

    internal static async Task Run(string root)
    {
        const string secret = "test-only-$123-secret";
        var settings = new BackupSettings { Bucket = "example-backups", Access = "example", Secret = secret }.Prepare(new());
        var blank = settings with { Access = "", Secret = "" };
        Reject(() => (blank with { Endpoint = "https://other.example.org" }).Prepare(settings));
        Reject(() => (settings with { Endpoint = "http://insecure.example.org" }).Prepare(settings));
        Reject(() => (settings with { Prefix = "../test" }).Prepare(settings));
        Reject(() => (settings with { Ca = "bad" }).Prepare(settings));
        Reject(() => (settings with { Region = "test\nexec: unsafe" }).Prepare(settings));
        Reject(() => (settings with { KeepDays = 0 }).Prepare(settings));
        Reject(() => (settings with { Revision = 0 }).Prepare(settings));
        Reject(() => (settings with { Region = "" }).Prepare(settings));
        Reject(() => (settings with { Region = "   " }).Prepare(settings));
        var custom = (settings with { Endpoint = "https://storage.invalid", PathStyle = true }).Prepare(settings);
        var cleared = custom with { Region = "", Access = "", Secret = "" };
        var implicitRegion = cleared.Prepare(custom);
        var explicitRegion = (implicitRegion with { Region = "us-east-1", Access = "", Secret = "" }).Prepare(implicitRegion);
        if (explicitRegion.Stream != custom.Stream || implicitRegion.Secret != secret ||
            EtcdRecovery.Destination(implicitRegion) != EtcdRecovery.Destination(custom) ||
            (cleared with { Region = "  " }).Prepare(custom).Stream != custom.Stream)
            throw new Exception("Blank custom region broke backup identity or credential reuse.");
        Reject(() => (cleared with { Region = "eu-west-2" }).Prepare(custom));
        var otherRegion = (custom with { Region = "eu-west-2" }).Prepare(custom);
        if (otherRegion.Stream == custom.Stream || EtcdRecovery.Destination(otherRegion) == EtcdRecovery.Destination(custom))
            throw new Exception("Different signing regions shared backup history.");
        foreach (var (destination, expected) in new[] { (implicitRegion, "us-east-1"), (otherRegion, "eu-west-2") })
        {
            using var client = EtcdSnapshots.Client(destination);
            var signed = await client.GetPreSignedURLAsync(new()
            {
                BucketName = destination.Bucket,
                Key = "test",
                Expires = DateTime.UtcNow.AddMinutes(1)
            });
            using var replica = JsonDocument.Parse(destination.Config(Path.Combine(root, "test.db")));
            if (!Uri.UnescapeDataString(signed).Contains($"/{expected}/s3/aws4_request") ||
                replica.RootElement.GetProperty("dbs")[0].GetProperty("replica").GetProperty("region").GetString() != expected)
                throw new Exception("Unexpected S3 signing scope or Litestream region.");
        }
        Console.WriteLine("PASS AWS region validation, custom endpoint signing overrides and backup identity continuity");
        var reused = blank.Prepare(settings);
        var config = reused.Config(Path.Combine(root, "backup.db"));
        if (reused.Secret != secret || reused.Stream != settings.Stream || settings.ToString().Contains(secret) ||
            !config.Contains(secret) || !config.Contains(reused.Stream)) throw new Exception("Backup destination or credential isolation failed.");
        var vault = new Vault(new EphemeralDataProtectionProvider());
        await using var services = new ServiceCollection().AddDbContextFactory<Store>(
            o => o.UseSqlite($"Data Source={root}/backup.db")).BuildServiceProvider();
        var factory = services.GetRequiredService<IDbContextFactory<Store>>();
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        await ManagerBackups.Initialize(db);
        await ManagerBackups.Initialize(db);
        await ManagerBackups.Save(db, vault, settings);
        var stored = await db.Database.SqlQueryRaw<string>("SELECT Protected AS Value FROM BackupSettings").SingleAsync();
        if (stored.Contains(secret) || (await ManagerBackups.Read(db, vault)).Secret != secret)
            throw new Exception("Backup settings were not protected and recoverable.");
        var kit = RecoveryKit.Pack(settings, [], "unique test passphrase");
        var empty = Directory.CreateDirectory(Path.Combine(root, "blank")).FullName;
        kit[^1] ^= 1;
        try { await RecoveryKit.Restore(empty, empty, kit, "unique test passphrase", null); throw new Exception("Modified kit accepted."); }
        catch (CryptographicException) { }
        try { await RecoveryKit.Restore(root, empty, kit, "", null); throw new Exception("Existing manager overwritten."); }
        catch (SafeError) { }

        var first = new Connection("https://first.example.org", "user", "example");
        var second = first with { Url = "https://second.example.org", Password = secret };
        var admin = new Admin { Hash = "example", Credentials = vault.Seal("vcenter", JsonSerializer.Serialize(first)) };
        if (vault.Read(admin) != first) throw new Exception("Legacy connection lost.");
        admin.Credentials = vault.Seal("vcenter", JsonSerializer.Serialize(new[] { first, second }));
        if (vault.Read(admin, second.Url) != second || vault.Read(admin) != first) throw new Exception("Cross-endpoint connection.");
        Reject(() => vault.Read(admin, "https://missing.example.org"));
        var job = new Job
        {
            Name = "example",
            Vip = "192.0.2.9",
            Status = "Maintenance queued",
            Plan = new("example", "192.0.2.9", new(), Window: MaintenanceWindow.Create(DateTime.UtcNow.AddHours(1), 30))
        };
        db.Add(job);
        await db.SaveChangesAsync();
        await SnapshotChecks(db, settings, job);
        var fixture = new Fixture();
        var worker = new Dispatcher(new(root), factory, vault, fixture, fixture, NullLogger<Dispatcher>.Instance);
        if (await worker.Next(default)) throw new Exception("Scheduled operation ran early.");
        job.Plan = job.Plan with { Window = new(DateTime.UtcNow.AddDays(-2), DateTime.UtcNow.AddDays(-1)) };
        await db.SaveChangesAsync();
        if (!await worker.Next(default)) throw new Exception("Missed window not reconciled.");
        await db.Entry(job).ReloadAsync();
        if (job.Status != "Maintenance paused" || job.Error?.Contains("expired") != true) throw new Exception("Expired window was not paused.");
        job.Status = "Complete";
        job.Kubeconfig = "protected";
        foreach (var app in new[] { AddOn.Get("flux-sync"), AddOn.Get("argo-sync") })
        {
            var source = new GitSource("https://git.example.org/org/operations.git", "main", "clusters/demo", "default", "robot", secret);
            Reject(() => GitOps.Validate(job, app, source with { Directory = "../private" }));
            Reject(() => GitOps.Validate(job, app, source with { Url = "http://git.example.org/repo.git" }));
            var recorder = new Commands();
            await GitOps.Apply(recorder, new(), root, job, app, source, default);
            var preview = GitOps.Preview(job, app, source);
            using var list = JsonDocument.Parse(preview);
            if (preview.Contains(secret) || preview.Contains(source.Username) ||
                !list.RootElement.GetProperty("items").EnumerateArray().Select(x => JsonSerializer.Serialize(x)).SequenceEqual(recorder.Resources))
                throw new Exception("GitOps preview contains credentials or differs from actual resource creation.");
            if (GitOps.Preview(job, app, source with { Username = "", Token = "" }).Contains("secretRef"))
                throw new Exception("Public repository preview requires credentials.");
            if (!recorder.Kinds.SequenceEqual(app.Id == "argo-sync" ? new[] { "Secret", "Application" } :
                new[] { "Secret", "GitRepository", "Kustomization" }) || !recorder.Waited) throw new Exception("Incorrect bootstrap plan.");
        }
        Console.WriteLine("PASS backup encryption and destination isolation, kit tamper, vCenter bindings, maintenance windows and GitOps manifests");
    }

    internal static byte[] SnapshotBytes()
    {
        byte[] pages = new byte[128 * 1024];
        pages[8] = 1;
        return [.. pages, .. SHA256.HashData(pages)];
    }

    private static async Task SnapshotChecks(Store db, BackupSettings settings, Job job)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var key = $"{settings.Root}/etcd/{job.Id}/{now}-{Guid.NewGuid():N}.snapshot";
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO EtcdCopies(Stream, JobId, Stamp, ObjectKey, Result)
            VALUES ({settings.Stream},{job.Id},{now},{key},'Running')
            """);
        if (await EtcdRecovery.Verified(db, settings).AnyAsync()) throw new Exception("Unverified snapshot accepted");
        var bytes = SnapshotBytes();
        var captured = new Job
        {
            Id = job.Id,
            Name = job.Name,
            Vip = job.Vip,
            Status = "Complete",
            HasKubeconfig = true,
            HasTalosconfig = true,
            Plan = job.Plan with { ControlCount = 1, WorkerCount = 0, ScheduleControls = true },
            Nodes = [new("cp", true, "vm-7", "192.0.2.7", DiskIdentity: "original private disk identity")]
        };
        const string info = "snapshot info: hash 0000abcd, revision 4321, total keys 567, total size 65536";
        var revision = EtcdSnapshots.Revision(info);
        await EtcdRecovery.Record(db, settings, captured, key, bytes.Length, SHA256.HashData(bytes), default, revision);
        var next = settings with { Stream = Guid.NewGuid().ToString("N") };
        var item = await EtcdRecovery.Verified(db, next).SingleAsync();
        var source = JsonSerializer.Deserialize<EtcdRecovery.Control[]>(item.SourceJson!)!;
        if (item.EtcdRevision != 4321 || item.SourceJson!.Contains("private disk identity") ||
            EtcdRecovery.Review(item, captured, source) != null ||
            EtcdRecovery.Review(item, captured, []) == null ||
            EtcdRecovery.Review(item, null, source) == null ||
            EtcdRecovery.Review(item with { TalosVersion = "v1.12.0" }, captured, source) == null)
            throw new Exception("Recovery source metadata did not match the saved inventory.");
        captured.Nodes = [captured.Nodes.Single() with { DiskIdentity = "different disk" }];
        if (EtcdRecovery.Review(item, captured, source)?.Contains("identity changed") != true)
            throw new Exception("Changed control-plane backing accepted.");
        if (!EtcdRecovery.Matches(next, item) || EtcdRecovery.Matches(next, item with { JobId = item.JobId + 1 }) ||
            await EtcdRecovery.Verified(db, next with { Bucket = "another-bucket" }).AnyAsync())
            throw new Exception("Snapshot destination or deployment identity mismatch.");
        using var verified = new MemoryStream();
        await EtcdRecovery.Verify(new MemoryStream(bytes), verified, item, default);
        if (verified.Position != 0 || !verified.ToArray().SequenceEqual(bytes)) throw new Exception("Invalid snapshot content");
        foreach (var input in new byte[][] { bytes[..^1], [.. bytes, 1], [.. bytes[..^1], 1] })
        {
            try
            {
                await EtcdRecovery.Verify(new MemoryStream(input), new MemoryStream(), item, default);
                throw new Exception("Changed snapshot was accepted.");
            }
            catch (SafeError) { }
        }
        var forged = bytes.ToArray();
        forged[0] ^= 1;
        try
        {
            var wrong = item with { Digest = Convert.ToHexStringLower(SHA256.HashData(forged)) };
            await EtcdRecovery.Verify(new MemoryStream(forged), new MemoryStream(), wrong, default);
            throw new Exception("Invalid embedded checksum accepted.");
        }
        catch (SafeError) { }
        var scheduled = settings with { Clusters = [job.Id] };
        var row = (await BackupHealth.Schedules(db, scheduled, default)).Single();
        if (row.LastSuccess != now || row.State(now, 24) != "Suspended · Maintenance queued")
            throw new Exception("Missing suspended backup status.");
        var completed = row with { Status = "Complete" };
        if (completed.State(now + 86500, 24) != "Overdue" ||
            (completed with { Result = "Failed" }).State(now, 24) != "Last attempt failed" ||
            completed.State(now, 24) != "Within schedule")
            throw new Exception("Inaccurate snapshot health.");
        await BackupHealth.Begin(db, settings, true, default);
        await BackupHealth.Passed(db, settings, DateTimeOffset.FromUnixTimeSeconds(now).UtcDateTime, default);
        var history = (await BackupHealth.Drills(db, settings, default)).Single();
        if (history.Passed != 1 || history.RecoveryPoint != now || (await BackupHealth.Drills(db, next, default)).Length != 0)
            throw new Exception("Invalid verification history.");
        await BackupHealth.Begin(db, settings, true, default);
        if ((await BackupHealth.Drills(db, settings, default)).Single() is not { Passed: 0, LastPass: not null })
            throw new Exception("Failed check lost last verified time.");
        var updated = settings with { Revision = settings.Revision + 1 };
        await BackupHealth.Begin(db, updated, true, default);
        if ((await BackupHealth.Drills(db, updated, default)).Single().LastPass != null)
            throw new Exception("New settings retained stale restore evidence.");
        Console.WriteLine("PASS persistent recovery points, suspended and overdue snapshot status");
        Console.WriteLine("PASS etcd verified download integrity, prior stream, destination binding and tamper rejection");
    }

    private sealed class Commands : ITools
    {
        public List<string> Kinds = [];
        public List<string> Resources = [];
        public bool Waited;
        public Task<Result> Run(string tool, string[] args, CancellationToken ct, Dictionary<string, string>? env = null,
            string? cwd = null, int seconds = 120, string? input = null)
        {
            if (tool != "kubectl" || args.Any(a => a.Contains("secret"))) throw new Exception("Unexpected tool or leaked secret.");
            if (args[0] == "wait") Waited = true;
            if (args[0] == "create")
            {
                using var item = JsonDocument.Parse(input!);
                var kind = item.RootElement.GetProperty("kind").GetString()!;
                if (kind != "Secret" && input!.Contains("test-only")) throw new Exception("Token outside Secret.");
                if (kind != "Secret") Resources.Add(input!);
                Kinds.Add(kind);
            }
            return Task.FromResult(new Result(0, "", ""));
        }
    }
}
