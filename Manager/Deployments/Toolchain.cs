using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Manager;

// Only reviewed artifacts from the embedded release manifest can be executed.
internal record ToolPin(string Name, string Version, string Digest, string Url, string? Archive = null)
{
    // The approved Intel macOS Argo CD client exceeds the normal 256 MiB bound.
    internal long DownloadLimit => Name == "argocd" && Url.EndsWith("/argocd-darwin-amd64", StringComparison.Ordinal)
        ? 272130672 : 256L << 20;
    internal string[] Probe => Name == "helm" ? ["version", "--template", "{{.Version}}"] : Name is "govc" or "litestream" ? ["version"] : ["version", "--client"];

    internal string? Parse(string output)
    {
        if (Name == "helm") return output.Trim() == "v" + Version ? Version : null;
        if (Name == "litestream") return Regex.IsMatch(output.Trim(), @"^\d+\.\d+\.\d+$") ? output.Trim() : null;
        var prefix = Name switch { "talosctl" => "Tag:", "kubectl" => "Client Version:", _ => "govc" };
        var match = Regex.Match(output, $@"(?m)^[ \t]*{prefix}[ \t]+v?([0-9]+\.[0-9]+\.[0-9]+)[ \t]*\r?$");
        return match.Success ? match.Groups[1].Value : null;
    }
}

internal sealed class Toolchain
{
    private record Digests(string Govc, string GovcArchive, string Talosctl, string Kubectl, string Litestream, string LitestreamArchive, string Helm, string HelmArchive, string Flux, string FluxArchive, string ArgoCd);
    private record Manifest(string Govc, string Talosctl, string Kubectl, string Litestream, string Helm, string Flux, string ArgoCd, Dictionary<string, Digests> Platforms);
    private readonly Dictionary<string, (long Length, DateTime Modified)> stamps = new();
    private readonly Lock gate = new();
    internal static readonly Toolchain Current = new();
    private readonly ToolPin[] optional;
    private readonly SemaphoreSlim optionalGate = new(1, 1);
    internal ToolPin[] Pins { get; }
    internal string Root { get; }
    internal string LegacyRoot { get; }
    internal string Platform { get; }
    internal bool Bundled { get; }
    private volatile string? problem;
    internal string? Problem => problem;
    internal bool Verified(string name) => stamps.ContainsKey(name);
    internal bool Ready => Problem == null && stamps.Count == Pins.Length;

    internal Toolchain(string? directory = null, string? platform = null)
    {
        using var stream = typeof(Toolchain).Assembly.GetManifestResourceStream("Manager.tools.lock.json")!;
        var m = JsonSerializer.Deserialize<Manifest>(stream)!;
        var os = OperatingSystem.IsMacOS() ? "darwin" : OperatingSystem.IsLinux() ? "linux" : "unsupported";
        var arch = RuntimeInformation.ProcessArchitecture switch { Architecture.Arm64 => "arm64", Architecture.X64 => "amd64", _ => "unsupported" };
        Platform = platform ?? $"{os}-{arch}";
        os = Platform.Split('-')[0];
        arch = Platform.Split('-')[1];
        if (!m.Platforms.TryGetValue(Platform, out var hashes))
            throw new SafeError("Manager tools require Linux or macOS on ARM64 or x64.");
        var system = os == "darwin" ? "Darwin" : "Linux";
        var cpu = arch == "amd64" ? "x86_64" : "arm64";
        Pins = [
            new("govc", m.Govc, hashes.Govc, $"https://github.com/vmware/govmomi/releases/download/v{m.Govc}/govc_{system}_{cpu}.tar.gz", hashes.GovcArchive),
            new("talosctl", m.Talosctl, hashes.Talosctl, $"https://github.com/siderolabs/talos/releases/download/v{m.Talosctl}/talosctl-{Platform}"),
            new("kubectl", m.Kubectl, hashes.Kubectl, $"https://dl.k8s.io/release/v{m.Kubectl}/bin/{os}/{arch}/kubectl"),
            new("litestream", m.Litestream, hashes.Litestream, $"https://github.com/benbjohnson/litestream/releases/download/v{m.Litestream}/litestream-{m.Litestream}-{os}-{cpu}.tar.gz", hashes.LitestreamArchive),
            new("helm", m.Helm, hashes.Helm, $"https://get.helm.sh/helm-v{m.Helm}-{Platform}.tar.gz", hashes.HelmArchive)
        ];
        optional = [
            new("flux", m.Flux, hashes.Flux, $"https://github.com/fluxcd/flux2/releases/download/v{m.Flux}/flux_{m.Flux}_{os}_{arch}.tar.gz", hashes.FluxArchive),
            new("argocd", m.ArgoCd, hashes.ArgoCd, $"https://github.com/argoproj/argo-cd/releases/download/v{m.ArgoCd}/argocd-{Platform}")
        ];
        Bundled = Environment.GetEnvironmentVariable("TALOS_MANAGER_BUNDLED") == "1";
        var parent = directory ?? Environment.GetEnvironmentVariable("TALOS_MANAGER_TOOLS") ??
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "talos-manager-tools");
        if (!Path.IsPathFullyQualified(parent)) throw new SafeError("TALOS_MANAGER_TOOLS requires an absolute path.");
        LegacyRoot = Path.Combine(parent, Platform, $"{m.Govc}-{m.Talosctl}-{m.Kubectl}");
        Root = $"{LegacyRoot}-{m.Litestream}-{m.Helm}";
    }

    private static async Task Verify(string path, string digest, string name, CancellationToken ct)
    {
        await using var file = File.OpenRead(path);
        var actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct));
        if (actual != digest) throw new SafeError($"{name} failed SHA-256 verification. Execution blocked.");
    }

    private async Task Install(ToolPin pin, string path, HttpClient client, bool repair, CancellationToken ct, ArtifactStore? artifacts = null)
    {
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var destination = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(destination, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var staging = Directory.CreateDirectory(Path.Combine(destination, ".install-" + Guid.NewGuid().ToString("N")), UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute).FullName;
        try
        {
            var legacy = Path.Combine(LegacyRoot, pin.Name);
            if (!repair && Stamp(legacy) != default)
            {
                // Keep previous releases usable offline. Only promote a private,
                // reverified copy, never a link to another release's executable.
                var copy = Path.Combine(staging, "prior");
                File.Copy(legacy, copy);
                await using var file = File.OpenRead(copy);
                if (Convert.ToHexStringLower(await SHA256.HashDataAsync(file, ct)) == pin.Digest)
                {
                    File.SetUnixFileMode(copy, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                    File.Move(copy, path, overwrite: true);
                    return;
                }
            }
            var download = Path.Combine(staging, "download");
            var binary = download;
            if (artifacts != null)
                await artifacts.Fetch(ArtifactCatalog.Tool(pin, Platform).Id, ct, download);
            else
            {
                using var response = await client.GetAsync(pin.Url, HttpCompletionOption.ResponseHeadersRead, ct);
                if (!response.IsSuccessStatusCode)
                    throw new SafeError($"Cannot download {pin.Name} (HTTP {(int)response.StatusCode}). Check access to the official release host.");
                await using (var output = new FileStream(download, FileMode.CreateNew, FileAccess.Write))
                {
                    await using var source = await response.Content.ReadAsStreamAsync(ct);
                    var buffer = new byte[81920];
                    int count;
                    while ((count = await source.ReadAsync(buffer, ct)) > 0)
                    {
                        if (output.Length + count > pin.DownloadLimit) throw new SafeError($"{pin.Name} download exceeded its approved size limit.");
                        await output.WriteAsync(buffer.AsMemory(0, count), ct);
                    }
                }
            }
            if (pin.Archive != null)
            {
                await Verify(download, pin.Archive, pin.Name, ct);
                binary = Path.Combine(staging, pin.Name);
                await using var gzip = new GZipStream(File.OpenRead(download), CompressionMode.Decompress);
                await using var tar = new TarReader(gzip);
                while (await tar.GetNextEntryAsync(cancellationToken: ct) is { } entry)
                {
                    if (entry.Name != (pin.Name == "helm" ? Platform + "/helm" : pin.Name) || entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile)) continue;
                    if (artifacts != null)
                        await artifacts.ExtractClient(entry.DataStream!, binary, entry.Length, ct);
                    else
                        await ArtifactDownloads.Copy(entry.DataStream!, binary, entry.Length, ct);
                    break;
                }
            }
            await Verify(binary, pin.Digest, pin.Name, ct);
            File.SetUnixFileMode(binary, UnixFileMode.UserRead | UnixFileMode.UserExecute | UnixFileMode.GroupRead |
                UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            File.Move(binary, path, overwrite: true);
        }
        finally { Directory.Delete(staging, true); }
    }

    private static (long, DateTime) Stamp(string path)
    {
        var file = new FileInfo(path);
        return file.Exists && file.LinkTarget == null ? (file.Length, file.LastWriteTimeUtc) : default;
    }

    internal async Task Prepare(bool install, bool repair, CancellationToken ct, HttpClient? source = null)
    {
        using var client = source == null ? new HttpClient() : null;
        foreach (var pin in Pins)
        {
            var path = Path.Combine(Root, pin.Name);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromMinutes(5));
                if (!File.Exists(path) || repair)
                {
                    if (!install || Bundled) throw new SafeError($"Missing managed {pin.Name} {pin.Version}.");
                    Console.WriteLine($"Installing verified {pin.Name} {pin.Version} for {Platform}…");
                    await Install(pin, path, source ?? client!, repair, timeout.Token);
                }
                var stamp = Stamp(path);
                if (stamp == default) throw new SafeError($"Expected a regular managed {pin.Name} binary.");
                await Verify(path, pin.Digest, pin.Name, timeout.Token);
                var result = await Tools.Execute(path, pin.Name, pin.Probe, timeout.Token, seconds: 10);
                var version = pin.Parse(result.Output);
                if (result.Code != 0 || version != pin.Version)
                    throw new SafeError($"Unsupported {pin.Name} version ({version ?? "unknown"}). Expected {pin.Version}.");
                if (stamp != Stamp(path)) throw new SafeError($"{pin.Name} changed during verification.");
                stamps[pin.Name] = stamp;
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is IOException or UnauthorizedAccessException or HttpRequestException or OperationCanceledException or SafeError or InvalidDataException)
            {
                problem = e is SafeError ? e.Message : $"Could not prepare {pin.Name} {pin.Version} ({e.GetType().Name}). Check HTTPS access, disk space and permissions.";
                return;
            }
        }
    }

    internal IEnumerable<ToolPin> AllPins => Pins.Concat(optional);

    internal ToolPin Pin(string name) => Pins.Concat(optional).Single(p => p.Name == name);

    private string OptionalPath(ToolPin pin, string? cache = null) =>
        Path.Combine(cache ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache"),
            "talos-manager", Platform, pin.Version, pin.Name);

    // Inspect existing files only. Opening Software updates must never install a client.
    internal async Task<List<(ToolPin Pin, bool Verified)>> InstalledTools(CancellationToken ct)
    {
        var result = new List<(ToolPin Pin, bool Verified)>();
        foreach (var pin in Pins)
        {
            var path = Path.Combine(Root, pin.Name);
            result.Add((pin, stamps.TryGetValue(pin.Name, out var expected) && expected == Stamp(path)));
        }
        foreach (var pin in optional)
        {
            var path = OptionalPath(pin);
            if (!File.Exists(path)) continue;
            try
            {
                var stamp = Stamp(path);
                await Verify(path, pin.Digest, pin.Name, ct);
                result.Add((pin, stamp != default && stamp == Stamp(path)));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SafeError)
            {
                result.Add((pin, false));
            }
        }
        return result;
    }

    // Optional clients are isolated from deployment readiness and the read-only bundled tools.
    internal async Task<string> GitOpsClient(string name, CancellationToken ct, string? cache = null, ArtifactStore? artifacts = null)
    {
        var pin = optional.Single(p => p.Name == name);
        var path = OptionalPath(pin, cache);
        await optionalGate.WaitAsync(ct);
        try
        {
            if (!File.Exists(path))
            {
                using var client = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
                await Install(pin, path, client, true, ct, artifacts);
            }
            if (Stamp(path) == default) throw new SafeError("Expected a regular managed GitOps client.");
            await Verify(path, pin.Digest, name, ct);
            return path;
        }
        finally { optionalGate.Release(); }
    }

    internal string Resolve(string name)
    {
        lock (gate)
        {
            if (!Ready) throw new SafeError(Problem ?? "Manager tools are not ready.");
            if (!stamps.TryGetValue(name, out var expected)) throw new ArgumentException("Unknown manager tool.");
            var path = Path.Combine(Root, name);
            if (Stamp(path) != expected)
            {
                problem = $"Managed {name} changed after startup. Restart to verify the toolset.";
                throw new SafeError(problem);
            }
            return path;
        }
    }
}
