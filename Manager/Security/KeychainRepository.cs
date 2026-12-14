using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.Logging.Abstractions;

namespace Manager;

// Each opaque XML record points to one immutable Keychain item. The framework
// still owns serialization, rotation, revocation and all cryptographic operations.
internal sealed class KeychainRepository(DirectoryInfo directory, IKeychain keychain) : IXmlRepository
{
    const string Reference = "talosKeychain";
    readonly FileSystemXmlRepository files = new(directory, NullLoggerFactory.Instance);

    internal static void Configure(IDataProtectionBuilder builder, DirectoryInfo directory, string? mode, IKeychain? keychain)
    {
        if (mode is not (null or "" or "off" or "migrate"))
            throw new InvalidOperationException("TALOS_MANAGER_KEYCHAIN accepts off or migrate. Leave unset for automatic selection.");

        var records = directory.GetFiles("*.xml").Select(f => (File: f, Xml: XElement.Load(f.FullName))).ToArray();
        var protectedRing = records.Any(r => r.Xml.Name == Reference);
        var legacy = records.Where(r => r.Xml.Name == "key").ToArray();
        if (protectedRing && (keychain == null || mode == "off"))
            throw new CryptographicException("This key ring requires the original macOS Keychain. Restore access before starting.");

        if (mode == "migrate" && keychain == null)
            throw new InvalidOperationException("Keychain migration requires macOS.");

        if (legacy.Length > 0 && protectedRing && mode != "migrate")
            throw new CryptographicException("Incomplete Keychain migration. Restore the backup or resume with TALOS_MANAGER_KEYCHAIN=migrate.");

        if (keychain == null || mode == "off" || (legacy.Length > 0 && mode != "migrate"))
        {
            builder.PersistKeysToFileSystem(directory);
            return;
        }

        var repository = new KeychainRepository(directory, keychain);
        // Do not let a missing Keychain entry appear to the framework as an
        // empty ring. Verify every reference before creating or replacing files.
        foreach (var record in records.Where(r => r.Xml.Name == Reference))
            repository.Resolve(record.Xml);

        if (legacy.Length > 0)
            repository.Migrate(legacy);
        builder.Services.Configure<KeyManagementOptions>(o => o.XmlRepository = repository);
    }

    public IReadOnlyCollection<XElement> GetAllElements() =>
        files.GetAllElements().Select(Resolve).ToArray();

    public void StoreElement(XElement element, string friendlyName) =>
        files.StoreElement(element.Name == "key" ? SaveKey(element) : element, friendlyName);

    XElement Resolve(XElement reference)
    {
        if (reference.Name == "revocation") return reference;
        if (reference.Name != Reference || !Guid.TryParse((string?)reference.Attribute("account"), out var account))
            throw new CryptographicException("Invalid macOS key ring reference. Restore the original ring.");
        var value = keychain.Read(account);
        try
        {
            if ((string?)reference.Attribute("sha256") != Convert.ToHexString(SHA256.HashData(value)))
                throw new CryptographicException("Keychain data does not match this key ring. Restore the matching backup.");
            return XElement.Parse(Encoding.UTF8.GetString(value));
        }
        finally { CryptographicOperations.ZeroMemory(value); }
    }

    XElement SaveKey(XElement key)
    {
        var account = Guid.NewGuid();
        var bytes = Encoding.UTF8.GetBytes(key.ToString(SaveOptions.DisableFormatting));
        try
        {
            keychain.Add(account, bytes);
            var reference = new XElement(Reference, new XAttribute("account", account),
                new XAttribute("sha256", Convert.ToHexString(SHA256.HashData(bytes))));
            Resolve(reference);
            return reference;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    void Migrate((FileInfo File, XElement Xml)[] keys)
    {
        // Verify all writes before any replacement. A crash between atomic
        // renames leaves a mixed ring that requires an explicit migration resume.
        var replacements = keys.Select(k => (k.File, Reference: SaveKey(k.Xml))).ToArray();
        foreach (var entry in replacements)
        {
            var path = entry.File.FullName;
            var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(staging, FileMode.CreateNew, FileAccess.Write))
                {
                    entry.Reference.Save(stream);
                    stream.Flush(flushToDisk: true);
                }
                File.Move(staging, path, overwrite: true);
            }
            finally { File.Delete(staging); }
        }
    }
}
