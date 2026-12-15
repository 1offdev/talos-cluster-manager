using System.IO.Compression;
using System.Text.Json;
using Manager;
using Microsoft.Extensions.Logging;

internal static class OperationLogChecks
{
    private sealed class Clock : TimeProvider
    {
        internal DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    public static void Run(string root)
    {
        var home = Directory.CreateDirectory(Path.Combine(root, "operation-log")).FullName;
        var path = Path.Combine(home, "logs");
        using var console = new StringWriter();
        var time = new Clock();
        var log = new OperationLog(home, time, console);
        var signal = log.Snapshot().Changed;
        var id = log.Write(LogLevel.Debug, "SSO", "Filtered step.");
        if (signal.IsCompleted || !OperationLog.IsReference(id)) throw new Exception("Incorrect initial level");
        log.Write(LogLevel.Information, "SSO", "Completed.", id);
        if (!signal.IsCompleted || log.Snapshot().Entries.Single().Reference != id) throw new Exception("Missing stream notification");

        log.Configure(new(LogLevel.Warning, 1, 2), true);
        log.Write(LogLevel.Debug, "Test", "Temporary step.");
        time.Now = time.Now.AddMinutes(15);
        log.Write(LogLevel.Debug, "Test", "Expired step.");
        if (log.DebugUntil != null || log.Snapshot().Entries.First().Message != "Temporary step.")
            throw new Exception("Debug did not expire");
        const string secret = "secret-marker-do-not-record";
        var logger = new SafeLogProvider(log).CreateLogger(secret);
        logger.LogError(new HttpRequestException(HttpRequestError.NameResolutionError, secret), "Authorization {Value}", secret);
        var json = console.ToString();
        if (json.Contains(secret) || !json.Contains("DNS lookup failed") || json.Contains("Filtered step") || json.Contains("Expired step"))
            throw new Exception("Unsafe console event or incorrect log level");
        foreach (var line in json.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            if (JsonSerializer.Deserialize<OperationEvent>(line, OperationLog.Json) == null) throw new Exception("Invalid structured log");
        using (var zip = new ZipArchive(new MemoryStream(LogEndpoints.Bundle(log))))
            foreach (var entry in zip.Entries)
            {
                using var reader = new StreamReader(entry.Open());
                if (reader.ReadToEnd().Contains(secret)) throw new Exception("Unsafe support bundle");
            }

        var padding = new string('x', 900);
        Parallel.For(0, 3400, i => log.Write(LogLevel.Warning, "Test", $"Event {i} {padding}"));
        string[] Files() => Directory.GetFiles(path, "*.jsonl");
        if (log.Snapshot().Entries.Length != OperationLog.Capacity || Files().Length != 2 ||
            Files().Any(f => new FileInfo(f).Length > 1024 * 1024) || File.ReadAllText(Path.Combine(path, "manager.1.jsonl")).Contains("Temporary step"))
            throw new Exception("Unbounded log retention");
        foreach (var file in Files())
            foreach (var line in File.ReadLines(file)) JsonSerializer.Deserialize<OperationEvent>(line, OperationLog.Json);
        log.Configure(new(LogLevel.Error, 1, 1), true);
        var restarted = new OperationLog(home, time, TextWriter.Null);
        if (Files().Length != 1 || restarted.Policy != new LogPolicy(LogLevel.Error, 1, 1) || restarted.DebugUntil != null)
            throw new Exception("Restart did not preserve limits and end debug");
        try
        {
            restarted.Configure(new(LogLevel.Trace, 500, 500), false);
            throw new Exception("Invalid limits accepted");
        }
        catch (ArgumentOutOfRangeException) { }
        var target = Path.Combine(path, "manager.jsonl");
        File.Delete(target);
        Directory.CreateDirectory(target);
        restarted.Write(LogLevel.Error, "Test", "Volume unavailable.");
        if (!restarted.DiskError || restarted.Snapshot().Entries.Length != 1) throw new Exception("Disk failure broke logging");
        Directory.Delete(target);
        restarted.Write(LogLevel.Error, "Test", "Volume recovered.");
        if (restarted.DiskError || !File.Exists(target)) throw new Exception("Log writes did not recover");
        Console.WriteLine("PASS structured logs, safe errors, debug timeout, concurrent rotation, retention, restart and disk failure");
    }
}
