using System.Security.Cryptography;
using System.Xml.Linq;
using Manager;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Extensions.DependencyInjection;

public static class KeychainChecks
{
    sealed class MemoryKeychain : IKeychain
    {
        public Dictionary<Guid, byte[]> Records { get; } = [];
        public bool FailRead { get; set; }

        public void Add(Guid account, byte[] value) => Records.Add(account, value.ToArray());

        public byte[] Read(Guid account) => !FailRead && Records.TryGetValue(account, out var bytes)
            ? bytes.ToArray() : throw new CryptographicException("Access denied.");
    }

    public static Task Run()
    {
        var directory = Directory.CreateTempSubdirectory("keychain-test-");
        try
        {
            TestRing(directory, legacy: false);
            TestRing(directory.CreateSubdirectory("legacy"), legacy: true);
        }
        finally { directory.Delete(recursive: true); }
        Console.WriteLine("PASS Keychain restart, migration, preserved key IDs and fail-closed access checks");
        return Task.CompletedTask;
    }

    static void TestRing(DirectoryInfo directory, bool legacy)
    {
        var keychain = new MemoryKeychain();
        ServiceProvider Start(string? mode = null)
        {
            var services = new ServiceCollection();
            KeychainRepository.Configure(services.AddDataProtection().SetApplicationName("TalosManager"), directory, mode, keychain);
            return services.BuildServiceProvider();
        }

        void ShouldFail(string? mode = null)
        {
            try { using var invalid = Start(mode); }
            catch (CryptographicException) { return; }
            throw new Exception("Unavailable Keychain item was accepted.");
        }

        string protectedText;
        Guid id;
        using (var app = Start(legacy ? "off" : null))
        {
            protectedText = app.GetDataProtector("test").Protect("sample");
            id = app.GetRequiredService<IKeyManager>().GetAllKeys().Single().KeyId;
        }

        var path = directory.GetFiles("key-*.xml").Single().FullName;
        if (legacy)
        {
            var original = File.ReadAllBytes(path);
            using (var unchanged = Start())
                Check(unchanged.GetDataProtector("test").Unprotect(protectedText) == "sample");
            Check(keychain.Records.Count == 0);
            keychain.FailRead = true;
            ShouldFail("migrate");
            Check(original.SequenceEqual(File.ReadAllBytes(path)));
            keychain.FailRead = false;
            using var migrated = Start("migrate");
            Check(migrated.GetDataProtector("test").Unprotect(protectedText) == "sample");

            // Simulate a crash between two atomic replacements by restoring
            // one file to its pre-migration state after a second key is added.
            var now = DateTimeOffset.UtcNow;
            var rotated = migrated.GetRequiredService<IKeyManager>().CreateNewKey(now, now.AddDays(90));
            File.WriteAllBytes(path, original);
            ShouldFail();
            using var resumed = Start("migrate");
            Check(resumed.GetDataProtector("test").Unprotect(protectedText) == "sample");
            Check(resumed.GetRequiredService<IKeyManager>().GetAllKeys().Any(k => k.KeyId == rotated.KeyId));
        }

        var reference = XElement.Load(path);
        Check(reference.Name == "talosKeychain" && !reference.HasElements && reference.IsEmpty);
        using (var restarted = Start())
        {
            Check(restarted.GetDataProtector("test").Unprotect(protectedText) == "sample");
            Check(restarted.GetRequiredService<IKeyManager>().GetAllKeys().Any(k => k.KeyId == id));
        }

        var snapshot = File.ReadAllBytes(path);
        var account = Guid.Parse(reference.Attribute("account")!.Value);
        ShouldFail("off");
        keychain.Records[account][0] ^= 1;
        ShouldFail();
        keychain.Records.Remove(account);
        ShouldFail();
        ShouldFail("migrate");
        Check(snapshot.SequenceEqual(File.ReadAllBytes(path)));
    }

    static void Check(bool valid)
    {
        if (!valid) throw new Exception("Keychain data protection invariant failed.");
    }
}
