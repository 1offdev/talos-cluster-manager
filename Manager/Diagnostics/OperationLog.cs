using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Manager;

internal record LogPolicy(LogLevel Minimum = LogLevel.Information, int FileMiB = 5, int Files = 4)
{
    internal bool Valid => Minimum is LogLevel.Information or LogLevel.Warning or LogLevel.Error &&
        FileMiB is 1 or 2 or 5 or 10 or 20 && Files is >= 1 and <= 10;
    internal long Limit => FileMiB * 1024L * 1024L;
}

internal record OperationEvent(DateTimeOffset Utc, LogLevel Level, string Area, string Message, string Reference);

// Only emit controlled event descriptions. Never pass a tool response, request, setting,
// remote error, exception text or arbitrary ILogger state to this sink.
public sealed class OperationLog
{
    internal const int Capacity = 500;
    private readonly Queue<OperationEvent> recent = new();
    private readonly Lock gate = new();
    private readonly string folder;
    private readonly TimeProvider clock;
    private readonly TextWriter output;
    private LogPolicy policy = new();
    private DateTimeOffset? debugUntil;
    private bool diskError;
    private TaskCompletionSource changed = Signal();
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter<LogLevel>() }
    };

    internal OperationLog(string root, TimeProvider? time = null, TextWriter? writer = null)
    {
        folder = Path.Combine(root, "logs");
        clock = time ?? TimeProvider.System;
        output = writer ?? Console.Out;
        Started = clock.GetUtcNow();
        try
        {
            Directory.CreateDirectory(folder);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            if (File.Exists(Settings))
            {
                var stored = JsonSerializer.Deserialize<LogPolicy>(File.ReadAllText(Settings), Json);
                if (stored is not { Valid: true }) throw new JsonException();
                policy = stored;
            }
            Prune();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            Write(LogLevel.Error, "Manager", "Could not load log settings or apply retention. Check data volume permissions and log settings.");
        }
    }

    private string Settings => Path.Combine(folder, "settings.json");
    private string FileName(int index) => Path.Combine(folder, index == 0 ? "manager.jsonl" : $"manager.{index}.jsonl");
    internal DateTimeOffset Started { get; }
    internal LogPolicy Policy { get { lock (gate) return policy; } }
    internal bool DiskError { get { lock (gate) return diskError; } }
    internal DateTimeOffset? DebugUntil { get { lock (gate) return debugUntil > clock.GetUtcNow() ? debugUntil : null; } }

    internal void Configure(LogPolicy next, bool debug)
    {
        if (!next.Valid) throw new ArgumentOutOfRangeException(nameof(next));
        lock (gate)
        {
            File.WriteAllText(Settings + ".tmp", JsonSerializer.Serialize(next, Json));
            File.Move(Settings + ".tmp", Settings, true);
            policy = next;
            debugUntil = debug ? clock.GetUtcNow().AddMinutes(15) : null;
            Prune();
            Emit(new(clock.GetUtcNow(), LogLevel.Information, "Manager",
                $"Logging updated. Minimum {policy.Minimum}, {policy.Files} files of {policy.FileMiB} MiB. " +
                (debug ? "Debug enabled for 15 minutes." : "Debug off."), NewReference()));
        }
    }

    private void Prune()
    {
        for (int i = 0; i < 10; i++)
        {
            var file = new FileInfo(FileName(i));
            if (file.Exists && (i >= policy.Files || file.Length > policy.Limit)) file.Delete();
        }
    }

    internal static string NewReference() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
    internal static bool IsReference(string? value) => value is { Length: 16 } && value.All(char.IsAsciiHexDigitLower);

    internal string Write(LogLevel level, string area, string message, string? reference = null)
    {
        var id = IsReference(reference) ? reference! : NewReference();
        lock (gate)
        {
            var now = clock.GetUtcNow();
            if (level >= (debugUntil > now ? LogLevel.Debug : policy.Minimum))
                Emit(new(now, level, area, message, id));
        }
        return id;
    }

    private void Emit(OperationEvent entry)
    {
        // Bound individual records even if a future call site supplies an unexpectedly large value.
        if (entry.Message.Length > 2048 || entry.Area.Length > 64)
            entry = entry with { Area = "Manager", Message = "Oversized diagnostic omitted." };
        if (recent.Count >= Capacity) recent.Dequeue();
        recent.Enqueue(entry);
        changed.TrySetResult();
        changed = Signal();
        var line = JsonSerializer.Serialize(entry, Json);
        try { output.WriteLine(line); }
        catch (IOException) { /* The data volume may still be available. */ }
        try
        {
            var bytes = Encoding.UTF8.GetBytes(line + "\n");
            var current = new FileInfo(FileName(0));
            if (current.Exists && current.Length + bytes.Length > policy.Limit)
            {
                File.Delete(FileName(policy.Files - 1));
                for (int i = policy.Files - 1; i > 0; i--)
                    if (File.Exists(FileName(i - 1))) File.Move(FileName(i - 1), FileName(i), true);
            }
            using var stream = new FileStream(current.FullName, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            stream.Write(bytes);
            diskError = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            if (!diskError) Console.Error.WriteLine("Manager log storage unavailable. Check free space and data volume permissions.");
            diskError = true;
        }
    }

    // Snapshot and wake-up handle are acquired atomically. Bursts share one notification.
    internal (OperationEvent[] Entries, Task Changed) Snapshot()
    {
        lock (gate) return (recent.Reverse().ToArray(), changed.Task);
    }

    internal static string Reason(Exception error)
    {
        for (Exception? e = error; e != null; e = e.InnerException)
        {
            var reason = e switch
            {
                HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError } or
                SocketException { SocketErrorCode: SocketError.HostNotFound or SocketError.TryAgain } => "DNS lookup failed. Check the hostname and resolver.",
                HttpRequestException { HttpRequestError: HttpRequestError.ProxyTunnelError } => "Proxy tunnel failed. Check proxy settings.",
                HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError } or AuthenticationException =>
                    "TLS verification failed. Check the certificate chain, hostname and expiry.",
                HttpRequestException { StatusCode: { } status } => $"Remote service returned HTTP {(int)status}. Check endpoint and permissions.",
                SocketException { SocketErrorCode: SocketError.ConnectionRefused } => "Connection refused. Check the port and service.",
                SocketException { SocketErrorCode: SocketError.TimedOut } or TimeoutException or OperationCanceledException =>
                    "Operation timed out or was cancelled. Check connectivity and retry when safe.",
                SocketException => "Network connection failed. Check routing and firewall rules.",
                Microsoft.Data.Sqlite.SqliteException => "SQLite operation failed. Check free space, permissions and database availability.",
                UnauthorizedAccessException => "Access denied. Check file permissions.",
                CryptographicException => "Cryptographic operation failed. Check protection keys and certificate configuration.",
                _ => null
            };
            if (reason != null) return reason;
        }
        return "Review the operation status and configuration before retrying.";
    }
}
