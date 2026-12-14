using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;

namespace Manager;

internal interface IKeychain
{
    void Add(Guid account, byte[] value);
    byte[] Read(Guid account);
}

// Use Security.framework directly. No secret crosses an argument list or shell.
[SupportedOSPlatform("macos")]
internal sealed class MacKeychain : IKeychain
{
    const string Security = "/System/Library/Frameworks/Security.framework/Security";
    const string Foundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    const string Service = "Talos Cluster Manager Data Protection";
    static readonly nint security = NativeLibrary.Load(Security);
    static readonly nint foundation = NativeLibrary.Load(Foundation);

    public void Add(Guid account, byte[] value)
    {
        using var query = Query(account);
        using var data = Own(CFDataCreate(0, value, value.Length));
        CFDictionarySetValue(query, Sec("kSecValueData"), data.DangerousGetHandle());
        GC.KeepAlive(data);
        Check(SecItemAdd(query, 0));
    }

    public byte[] Read(Guid account)
    {
        using var query = Query(account);
        CFDictionarySetValue(query, Sec("kSecReturnData"), Constant(foundation, "kCFBooleanTrue"));
        Check(SecItemCopyMatching(query, out var result));
        using var data = Own(result);
        var size = CFDataGetLength(data);
        if (size is <= 0 or > 1048576)
            throw new CryptographicException("Invalid Talos Manager Keychain entry length.");
        byte[] value = new byte[(int)size];
        Marshal.Copy(CFDataGetBytePtr(data), value, 0, value.Length);
        GC.KeepAlive(data);
        return value;
    }

    static Owned Query(Guid account)
    {
        using var service = Own(CFStringCreateWithCString(0, Service, 0x08000100)); // UTF-8
        using var name = Own(CFStringCreateWithCString(0, account.ToString("D"), 0x08000100));
        // The CFType callbacks retain the strings and value data until the query is released.
        var query = Own(CFDictionaryCreateMutable(0, 0,
            NativeLibrary.GetExport(foundation, "kCFTypeDictionaryKeyCallBacks"),
            NativeLibrary.GetExport(foundation, "kCFTypeDictionaryValueCallBacks")));
        CFDictionarySetValue(query, Sec("kSecClass"), Sec("kSecClassGenericPassword"));
        CFDictionarySetValue(query, Sec("kSecAttrService"), service.DangerousGetHandle());
        CFDictionarySetValue(query, Sec("kSecAttrAccount"), name.DangerousGetHandle());
        GC.KeepAlive(service);
        GC.KeepAlive(name);
        return query;
    }

    static nint Sec(string symbol) => Constant(security, symbol);
    static nint Constant(nint library, string symbol) => Marshal.ReadIntPtr(NativeLibrary.GetExport(library, symbol));

    static void Check(int status)
    {
        if (status != 0)
            throw new CryptographicException($"Keychain access failed (OSStatus {status}). Unlock the original login Keychain and allow access to Talos Cluster Manager data protection keys.");
    }

    static Owned Own(nint value) => value == 0 ? throw new CryptographicException("Keychain returned no data.") : new Owned(value);

    sealed class Owned : SafeHandle
    {
        internal Owned(nint value) : base(0, true) => SetHandle(value);
        public override bool IsInvalid => handle == 0;
        protected override bool ReleaseHandle()
        {
            CFRelease(handle);
            return true;
        }
    }

    [DllImport(Security)] static extern int SecItemAdd(Owned attributes, nint result);
    [DllImport(Security)] static extern int SecItemCopyMatching(Owned query, out nint result);
    [DllImport(Foundation)] static extern nint CFDictionaryCreateMutable(nint allocator, nint capacity, nint keys, nint values);
    [DllImport(Foundation)] static extern void CFDictionarySetValue(Owned dictionary, nint key, nint value);
    [DllImport(Foundation)] static extern nint CFStringCreateWithCString(nint allocator, [MarshalAs(UnmanagedType.LPUTF8Str)] string text, uint encoding);
    [DllImport(Foundation)] static extern nint CFDataCreate(nint allocator, [In] byte[] bytes, nint length);
    [DllImport(Foundation)] static extern nint CFDataGetLength(Owned data);
    [DllImport(Foundation)] static extern nint CFDataGetBytePtr(Owned data);
    [DllImport(Foundation)] static extern void CFRelease(nint value);
}
