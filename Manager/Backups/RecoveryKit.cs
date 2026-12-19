using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Manager;

internal static class RecoveryKit
{
    private sealed record Payload(BackupSettings Settings, string[] Ring);
    private static ReadOnlySpan<byte> Header => "TCM1"u8;

    internal static byte[] Pack(BackupSettings settings, string[] ring, string phrase)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(new Payload(settings, ring));
        var result = new byte[48 + plain.Length];
        Header.CopyTo(result);
        RandomNumberGenerator.Fill(result.AsSpan(4, 28));
        var key = Rfc2898DeriveBytes.Pbkdf2(phrase, result.AsSpan(4, 16), 600000, HashAlgorithmName.SHA256, 32);
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Encrypt(result.AsSpan(20, 12), plain, result.AsSpan(48), result.AsSpan(32, 16), Header);
            return result;
        }
        finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(plain); }
    }

    private static Payload Unpack(byte[] data, string phrase)
    {
        if (!data.AsSpan().StartsWith(Header) || data.Length <= 48) throw new SafeError("Invalid recovery kit.");
        var key = Rfc2898DeriveBytes.Pbkdf2(phrase, data.AsSpan(4, 16), 600000, HashAlgorithmName.SHA256, 32);
        var plain = new byte[data.Length - 48];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(data.AsSpan(20, 12), data.AsSpan(48), data.AsSpan(32, 16), plain, Header);
            return JsonSerializer.Deserialize<Payload>(plain)!;
        }
        finally { CryptographicOperations.ZeroMemory(key); CryptographicOperations.ZeroMemory(plain); }
    }

    internal static string Fingerprint(IEnumerable<XElement> elements)
    {
        var records = elements.Select(x => x.ToString(SaveOptions.DisableFormatting)).Order(StringComparer.Ordinal);
        return Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", records))));
    }

    internal static async Task<IResult> Download(HttpContext ctx, IAntiforgery csrf, Store db, Vault vault,
        IOptions<KeyManagementOptions> options, IPasswordHasher<Admin> hasher)
    {
        if (!await csrf.IsRequestValidAsync(ctx)) return Results.BadRequest();
        var form = await ctx.Request.ReadFormAsync();
        string phrase = form["phrase"].ToString(), password = form["password"].ToString();
        var admin = await db.Admins.SingleAsync();
        if (phrase.Length is < 20 or > 512 || phrase == password || phrase != form["confirm"].ToString() ||
            string.IsNullOrWhiteSpace(phrase) || hasher.VerifyHashedPassword(admin, admin.Hash, password) == PasswordVerificationResult.Failed)
            return Results.BadRequest("Check the local password and both copies of the separate recovery passphrase.");
        var settings = await ManagerBackups.Read(db, vault);
        if (settings.Stream == "" || options.Value.XmlRepository is not { } repository)
            return Results.BadRequest("Save the S3 destination first. Verify the protection key store is available.");
        var elements = repository.GetAllElements();
        var ring = elements.Select(x => x.ToString(SaveOptions.DisableFormatting)).ToArray();
        if (ring.Length == 0) return Results.Conflict("No protection keys found.");
        var kit = Pack(settings, ring, phrase);
        await db.Database.ExecuteSqlAsync($"""
            INSERT OR REPLACE INTO KitExports(Id,Revision,Fingerprint,Stamp)
            VALUES(1,{settings.Revision},{Fingerprint(elements)},{DateTimeOffset.UtcNow.ToUnixTimeSeconds()})
            """);
        await Audit.Write(db, "admin", "Download", "Issued recovery kit");
        return Results.File(kit, "application/octet-stream", "manager-recovery.tcm");
    }

    private static async Task<(byte[] Data, string Phrase)> ReadInput()
    {
        // stdin contains one passphrase line followed by the binary kit. No secrets in argv or environment.
        using var input = Console.OpenStandardInput();
        var bytes = new MemoryStream();
        var buffer = new byte[8192];
        int count;
        while ((count = await input.ReadAsync(buffer)) > 0)
        {
            if (bytes.Length + count > 8388608) throw new SafeError("Recovery kit exceeds 8 MiB.");
            bytes.Write(buffer, 0, count);
        }
        var all = bytes.ToArray();
        var line = Array.IndexOf(all, (byte)10);
        if (line < 1) throw new SafeError("Provide the passphrase followed by the kit on standard input.");
        var phrase = System.Text.Encoding.UTF8.GetString(all, 0, line).TrimEnd('\r');
        return (all[(line + 1)..], phrase);
    }

    internal static async Task<BackupSettings> ReadDestination()
    {
        var (data, phrase) = await ReadInput();
        return Unpack(data, phrase).Settings;
    }

    internal static async Task Run(string root, string keys, string[] args)
    {
        try
        {
            if (args.Length > 2) throw new SafeError("Use --recover with an optional UTC timestamp.");
            var (data, phrase) = await ReadInput();
            await Restore(root, keys, data, phrase, args.ElementAtOrDefault(1));
            Console.WriteLine("Recovery complete. Start the manager and sign in with the backed-up local administrator password. Review paused operations and disabled integrations.");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex is SafeError ? ex.Message : "Recovery failed. Check the kit, passphrase, original keys, storage access and image version.");
            Environment.ExitCode = 1;
        }
    }

    internal static async Task Restore(string root, string keys, byte[] data, string phrase, string? timestamp)
    {
        var target = Path.Combine(root, "manager.db");
        if (Directory.EnumerateFileSystemEntries(root).Any(p => Path.GetFileName(p) != "instance.lock") ||
            Directory.EnumerateFileSystemEntries(keys).Any())
            throw new SafeError("Recovery requires fresh, empty data and key directories. Existing state was left intact.");
        var payload = Unpack(data, phrase);
        string[] when = [];
        if (timestamp != null)
        {
            if (!DateTime.TryParseExact(timestamp, "yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out _)) throw new SafeError("Use UTC format YYYY-MM-DDTHH:MM:SSZ.");
            when = ["-timestamp", timestamp];
        }
        var stage = Directory.CreateDirectory(Path.Combine(root, "recover-" + Guid.NewGuid().ToString("N"))).FullName;
        var temporary = Path.Combine(stage, "manager.db");
        var stagedKeys = Directory.CreateDirectory(Path.Combine(stage, "keys"));
        var written = new List<string>();
        try
        {
            foreach (var xml in payload.Ring)
            {
                var element = XElement.Parse(xml);
                if (element.Name != "key" && element.Name != "revocation") throw new SafeError("Unexpected key record.");
                element.Save(Path.Combine(stagedKeys.FullName, Guid.NewGuid().ToString("N") + ".xml"));
            }
            var result = await Tools.Execute(Toolchain.Current.Resolve("litestream"), "litestream",
                ["restore", "-no-expand-env", "-config", "-", .. when, "-o", temporary, target],
                default, cwd: stage, seconds: 900, input: payload.Settings.Config(target, stage: stage));
            if (result.Code != 0) throw new SafeError("Litestream could not restore the requested copy. Check S3 credentials, TLS, retention and time.");
            var provider = DataProtectionProvider.Create(stagedKeys, b => b.SetApplicationName("TalosManager").DisableAutomaticKeyGeneration());
            await Sanitize(temporary, new Vault(provider), payload.Settings.Stream);
            foreach (var file in stagedKeys.GetFiles("*.xml"))
            {
                var destination = Path.Combine(keys, file.Name);
                File.Copy(file.FullName, destination);
                written.Add(destination);
            }
            File.Move(temporary, target);
        }
        catch
        {
            foreach (var file in written) File.Delete(file);
            throw;
        }
        finally { Directory.Delete(stage, true); }
    }

    internal static async Task Sanitize(string file, Vault vault, string stream)
    {
        var cs = new SqliteConnectionStringBuilder { DataSource = file, Pooling = false, Mode = SqliteOpenMode.ReadWrite };
        await using var db = new Store(new DbContextOptionsBuilder<Store>().UseSqlite(cs.ToString()).Options);
        await db.Database.OpenConnectionAsync();
        await db.Database.ExecuteSqlRawAsync("PRAGMA trusted_schema=OFF; PRAGMA journal_mode=DELETE;");
        using var check = db.Database.GetDbConnection().CreateCommand();
        check.CommandText = "PRAGMA integrity_check";
        if ((string?)await check.ExecuteScalarAsync() != "ok") throw new SafeError("Restored database failed integrity verification.");
        var settings = await ManagerBackups.Read(db, vault);
        if (settings.Stream != stream) throw new SafeError("The database belongs to a different backup stream.");
        var admin = await db.Admins.SingleAsync();
        if (admin.Credentials != null) vault.Read(admin);
        foreach (var job in await db.Jobs.ToListAsync())
        {
            if (job.Secrets != null) vault.Open("job-" + job.Id, job.Secrets);
            if (job.Generated != null) vault.Open("job-" + job.Id, job.Generated);
            if (job.Kubeconfig != null) vault.Open("kubeconfig-" + job.Id, job.Kubeconfig);
            if (job.Talosconfig != null) vault.Open("talosconfig-" + job.Id, job.Talosconfig);
            if (job.Status is "Complete" or "Cancelled" or "Destroyed") continue;
            job.Status = job.Status.ToLowerInvariant() switch
            {
                var s when s.Contains("teardown") || s.Contains("destroy") => "Teardown paused",
                var s when s.Contains("rollback") || s.Contains("rolling back") => "Rollback paused",
                var s when s.Contains("upgrad") => "Upgrade paused",
                var s when s.Contains("config") => "Config paused",
                var s when s.Contains("maint") => "Maintenance paused",
                _ => "Paused"
            };
            job.Error = "Recovered from backup. Verify live state before resuming.";
            job.Record(job.Error);
        }
        await db.SaveChangesAsync();
        await Passkeys.Initialize(db);
        await Audit.Schema(db);
        await AccessGroups.Initialize(db);
        await Audit.Write(db, "system:recovery", "Backup", "Recovered database · paused work and reset external access");
        // Reusing the old stream could overwrite newer history. Re-enrol external access after review.
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE Accounts SET Enabled=0;
            UPDATE AccessGroups SET Enabled=0;
            DELETE FROM Sso;
            DELETE FROM ManagerPasskeys;
            DELETE FROM MemberPasskeys;
            DELETE FROM WebhookQueue;
            UPDATE NotificationSettings SET Endpoint=NULL;
            """);
        await ManagerBackups.Initialize(db);
        await db.Database.ExecuteSqlRawAsync("DELETE FROM EtcdRequests; DELETE FROM KitExports;");
        await IntegrationWorker.PauseRestored(db);
        await WorkerPolicy.Initialize(db);
        await db.Database.ExecuteSqlRawAsync("DELETE FROM WorkerPolicies;");
        await ManagerBackups.Save(db, vault, settings with
        {
            Stream = Guid.NewGuid().ToString("N"),
            Enabled = false,
            Clusters = [],
            Revision = settings.Revision + 1
        });
    }
}
