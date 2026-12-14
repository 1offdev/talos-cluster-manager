using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace Manager;

internal sealed record BackupSettings
{
    public string Endpoint { get; set; } = "";
    public string Ca { get; set; } = "";
    private const string DefaultRegion = "us-east-1";
    public string Region { get; set; } = DefaultRegion;
    public string Bucket { get; set; } = "";
    public string Prefix { get; set; } = "talos-manager";
    public string Access { get; set; } = "";
    public string Secret { get; set; } = "";
    public bool PathStyle { get; set; }
    public int SyncSeconds { get; set; } = 5;
    public int SnapshotHours { get; set; } = 24;
    public int ValidationHours { get; set; }
    public bool Retention { get; set; } = true;
    public bool VerifyCompaction { get; set; } = true;
    public string StorageClass { get; set; } = "";
    public string KmsKey { get; set; } = "";
    public int KeepDays { get; set; } = 7;
    public bool Enabled { get; set; }
    public string Stream { get; set; } = "";
    public int[] Clusters { get; set; } = [];
    public int EtcdHours { get; set; } = 24;
    public int Revision { get; set; }
    public string Root => $"{Prefix}/{Stream}";
    public override string ToString() => "Backup settings (redacted)";

    internal BackupSettings Prepare(BackupSettings previous)
    {
        if (Revision != previous.Revision) throw new SafeError("Settings changed in another session. Reload this page.");
        if (Endpoint != "" && (!Uri.TryCreate(Endpoint, UriKind.Absolute, out var url) ||
            url.Scheme != "https" || url.UserInfo != "" || url.PathAndQuery != "/" || url.Fragment != "" ||
            url.GetLeftPart(UriPartial.Authority) != Endpoint.TrimEnd('/')))
            throw new SafeError("Use the HTTPS origin of your S3 service without a path, query or credentials.");
        var region = Region;
        if (string.IsNullOrWhiteSpace(region))
        {
            if (Endpoint == "") throw new SafeError("Enter the AWS region for your bucket.");
            region = DefaultRegion;
        }
        if (!Regex.IsMatch(Bucket, @"\A[a-z0-9][a-z0-9.-]{1,61}[a-z0-9]\z") || Bucket.Contains("..") ||
            !Regex.IsMatch(region, @"\A[a-z0-9-]{1,63}\z") || Prefix.Length > 160 ||
            Prefix.Split('/').Any(p => !Regex.IsMatch(p, @"\A[a-zA-Z0-9_-][a-zA-Z0-9._-]*\z")))
            throw new SafeError("Check the bucket, region and prefix. Use simple directory names without a leading or trailing slash.");
        if (KeepDays is < 2 or > 365 || SyncSeconds is < 1 or > 300 || EtcdHours is < 1 or > 168)
            throw new SafeError("Use 2–365 days of retention, a 1–300 second sync interval and 1–168 hours between etcd snapshots.");
        if (SnapshotHours is < 1 or > 24 || ValidationHours is < 0 or > 168 ||
            !Regex.IsMatch(StorageClass, @"\A[A-Z0-9_]{0,64}\z") || KmsKey.Length > 512 || KmsKey.Any(char.IsControl))
            throw new SafeError("Review snapshot frequency, validation, storage class and KMS key.");
        var same = Endpoint == previous.Endpoint && region == previous.Region && Bucket == previous.Bucket &&
            Prefix == previous.Prefix && PathStyle == previous.PathStyle && previous.Stream != "";
        if (Ca != "" && (Ca.Length > 20000 || Endpoint == "")) throw new SafeError("Use private CA trust only for a custom HTTPS endpoint.");
        if (Ca != "") Ca = VCenterTls.Normalize(Ca);
        var reuse = same && Ca == previous.Ca && Access == "" && Secret == "";
        if (!reuse && (string.IsNullOrWhiteSpace(Access) || string.IsNullOrWhiteSpace(Secret) ||
            Access.Length > 256 || Secret.Length > 1024 || Access.Any(char.IsControl) || Secret.Any(char.IsControl)))
            throw new SafeError("Enter both S3 credentials for a new destination or credential change.");
        return this with
        {
            Region = region,
            Access = reuse ? previous.Access : Access,
            Secret = reuse ? previous.Secret : Secret,
            Stream = same ? previous.Stream : Guid.NewGuid().ToString("N"),
            Revision = Revision + 1,
            Clusters = Clusters.Distinct().ToArray()
        };
    }

    internal string Config(string database, string? socket = null, string? stage = null)
    {
        // JSON is accepted as YAML. Disable environment expansion on every Litestream call.
        var replica = new Dictionary<string, object>
        {
            ["type"] = "s3",
            ["path"] = Root + "/manager.db",
            ["bucket"] = Bucket,
            ["region"] = Region,
            ["access-key-id"] = Access,
            ["secret-access-key"] = Secret,
            ["force-path-style"] = PathStyle,
            ["sync-interval"] = $"{SyncSeconds}s"
        };
        if (Ca != "")
        {
            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Ca)));
            var path = Path.Combine(stage ?? Path.GetDirectoryName(database)!, "s3-ca-" + digest + ".pem");
            if (!File.Exists(path)) File.WriteAllText(path, Ca);
            replica["ca-file"] = path;
        }
        if (Endpoint.Length > 0) replica["endpoint"] = Endpoint;
        if (StorageClass != "") replica["storage-class"] = StorageClass;
        if (KmsKey != "") replica["sse-kms-key-id"] = KmsKey;
        return JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["verify-compaction"] = VerifyCompaction,
            ["socket"] = new { enabled = socket != null, path = socket ?? "" },
            ["retention"] = new { enabled = Retention },
            ["validation"] = new { interval = $"{ValidationHours}h" },
            ["snapshot"] = new { interval = $"{SnapshotHours}h", retention = $"{KeepDays * 24}h" },
            ["dbs"] = new[] { new Dictionary<string, object> {
                ["path"] = database, ["meta-path"] = database + "-" + Stream + ".litestream", ["replica"] = replica } }
        });
    }
}

internal static class ManagerBackups
{
    public static void AddManagerBackups(this IServiceCollection services)
    {
        services.AddSingleton<BackupWorker>();
        services.AddHostedService(sp => sp.GetRequiredService<BackupWorker>());
        services.AddSingleton<EtcdSnapshots>();
        services.AddHostedService(sp => sp.GetRequiredService<EtcdSnapshots>());
    }

    public static Task Initialize(Store db) => db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS BackupSettings (Id INTEGER PRIMARY KEY, Protected TEXT NOT NULL, Revision INTEGER NOT NULL, Probe TEXT);
        CREATE TABLE IF NOT EXISTS BackupVerifications (
            Stream TEXT NOT NULL, Revision INTEGER NOT NULL, Historical INTEGER NOT NULL, Attempt INTEGER NOT NULL,
            Passed INTEGER NOT NULL, LastPass INTEGER, RecoveryPoint INTEGER, PRIMARY KEY(Stream, Historical));
        CREATE TABLE IF NOT EXISTS EtcdRequests (Stream TEXT NOT NULL, JobId INTEGER NOT NULL, PRIMARY KEY(Stream, JobId));
        CREATE TABLE IF NOT EXISTS KitExports (Id INTEGER PRIMARY KEY, Revision INTEGER NOT NULL, Fingerprint TEXT NOT NULL, Stamp INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS EtcdIntegrity (
            ObjectKey TEXT PRIMARY KEY REFERENCES EtcdCopies(ObjectKey) ON DELETE CASCADE, Destination TEXT NOT NULL,
            ClusterName TEXT NOT NULL, Vip TEXT NOT NULL, TalosVersion TEXT NOT NULL, KubernetesVersion TEXT NOT NULL,
            Bytes INTEGER NOT NULL, Digest TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS EtcdCopies (Stream TEXT NOT NULL, JobId INTEGER NOT NULL, Stamp INTEGER NOT NULL, ObjectKey TEXT PRIMARY KEY, Result TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS EtcdSources (
            ObjectKey TEXT PRIMARY KEY REFERENCES EtcdCopies(ObjectKey) ON DELETE CASCADE,
            SourceJson TEXT NOT NULL, EtcdRevision INTEGER);
        CREATE INDEX IF NOT EXISTS IX_EtcdCopies_Schedule ON EtcdCopies(Stream,JobId,Stamp);
        """);

    internal static async Task<BackupSettings> Read(Store db, Vault vault, CancellationToken ct = default)
    {
        var row = await db.Database.SqlQueryRaw<string>("SELECT Protected AS Value FROM BackupSettings WHERE Id=1").SingleOrDefaultAsync(ct);
        return row == null ? new() : JsonSerializer.Deserialize<BackupSettings>(vault.Open("backup-s3", row))!;
    }

    internal static async Task Save(Store db, Vault vault, BackupSettings current)
    {
        var candidates = await db.Jobs.Where(j => j.Status != "Destroyed").Select(j => new { j.Id, j.Intent }).ToArrayAsync();
        var ids = candidates.Where(j => !JsonSerializer.Deserialize<Plan>(j.Intent)!.Imported).Select(j => j.Id);
        if (current.Clusters.Except(ids).Any()) throw new SafeError("Choose completed clusters only.");
        var sealedConfig = vault.Seal("backup-s3", JsonSerializer.Serialize(current));
        if (await db.Database.ExecuteSqlAsync($"""
            INSERT INTO BackupSettings(Id,Protected,Revision) VALUES(1,{sealedConfig},{current.Revision})
            ON CONFLICT(Id) DO UPDATE SET Protected=excluded.Protected,Revision=excluded.Revision
            WHERE BackupSettings.Revision=excluded.Revision-1
            """) != 1) throw new SafeError("Another administrator changed the settings. Reload.");
    }
}
