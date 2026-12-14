using Manager;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

// Only accepts a loopback Moto port. Never read production configuration or AWS credentials.
internal sealed class S3Checks : ITools
{
    public static async Task Run(string root, int port, string ca)
    {
        var settings = new BackupSettings
        {
            Bucket = "example-backups",
            Endpoint = $"https://127.0.0.1:{port}",
            Region = "",
            PathStyle = true,
            Access = "testing",
            Secret = "test-only",
            Ca = await File.ReadAllTextAsync(ca)
        }.Prepare(new());
        await using var services = new ServiceCollection().AddDbContextFactory<Store>(
            o => o.UseSqlite($"Data Source={root}/s3.db")).BuildServiceProvider();
        var factory = services.GetRequiredService<IDbContextFactory<Store>>();
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        await ManagerBackups.Initialize(db);
        var vault = new Vault(new EphemeralDataProtectionProvider());
        var job = new Job
        {
            Name = "example",
            Vip = "192.0.2.7",
            Plan = new("example", "192.0.2.7", new()),
            Nodes = [new("cp", true, "vm-1", "192.0.2.8")],
            Status = "Complete",
            Talosconfig = vault.Seal("talosconfig-1", "test-only")
        };
        db.Add(job);
        await db.SaveChangesAsync();
        settings.Clusters = [job.Id];
        await ManagerBackups.Save(db, vault, settings);
        var worker = new EtcdSnapshots(factory, vault, new(root), new S3Checks());
        await worker.Capture(db, settings, job.Id, default);
        await worker.Capture(db, settings, job.Id, default);
        var first = await EtcdRecovery.Verified(db, settings).SingleAsync();
        await worker.Request(db, settings.Revision, job.Id);
        await worker.Capture(db, settings, job.Id, default);
        if (await EtcdRecovery.Verified(db, settings).CountAsync() != 2) throw new Exception("Manual snapshot missing.");
        using var client = EtcdSnapshots.Client(settings);
        using var obj = await client.GetObjectAsync(settings.Bucket, first.ObjectKey);
        using var copy = new MemoryStream();
        await EtcdRecovery.Verify(obj.ResponseStream, copy, first, default);
        if (!copy.ToArray().SequenceEqual(BackupChecks.SnapshotBytes())) throw new Exception("Unexpected snapshot content.");
        var output = Path.Combine(root, "verified.snapshot");
        await EtcdOperator.Fetch(settings, first, output, default);
        if (!File.ReadAllBytes(output).SequenceEqual(copy.ToArray())) throw new Exception("Offline recovery content changed.");
        if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(output) & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) != 0)
            throw new Exception("Snapshot file permissions too broad.");
        foreach (var invalid in new[] { first, first with { Stream = Guid.NewGuid().ToString("N") }, first with { Digest = new string('0', 64) } })
        {
            try
            {
                await EtcdOperator.Fetch(settings, invalid, first == invalid ? output : output + ".new", default);
                throw new Exception("Unsafe snapshot export accepted.");
            }
            catch (SafeError) { }
        }
        if (File.Exists(output + ".new") || Directory.GetFiles(root, "*.partial").Length != 0)
            throw new Exception("Incomplete snapshot remained on disk.");
        Console.WriteLine("PASS native S3 recovery, overwrite refusal, destination and checksum gates");
        Console.WriteLine("PASS S3 etcd scheduled upload, duplicate check, manual copy and verified download");
    }

    public Task<Result> Run(string tool, string[] args, CancellationToken ct, Dictionary<string, string>? env = null,
        string? cwd = null, int seconds = 120, string? input = null)
    {
        if (tool != "talosctl" || args[0] != "etcd" || args[1] != "snapshot" ||
            File.ReadAllText(Path.Combine(cwd!, "talosconfig")) != "test-only") throw new Exception("Unexpected operation");
        File.WriteAllBytes(args[2], BackupChecks.SnapshotBytes());
        return Task.FromResult(new Result(0, "", ""));
    }
}
