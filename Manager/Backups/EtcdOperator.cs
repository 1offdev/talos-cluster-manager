using System.Text.Json;

namespace Manager;

// These entry points run before application, database and tool initialization.
// Neither operation connects to a cluster or modifies an existing file.
internal static class EtcdOperator
{
    internal static async Task<int> Run(string[] args)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(15));
        try
        {
            switch (args)
            {
                case ["--verify-etcd", var path, var expected] when EtcdRecovery.ValidDigest(expected):
                    await using (var input = File.OpenRead(path))
                    {
                        var digest = await EtcdRecovery.Checksum(input, input.Length, null, limit.Token);
                        if (!string.Equals(expected, digest, StringComparison.OrdinalIgnoreCase))
                            throw new SafeError("The snapshot differs from the expected SHA-256.");
                        Console.WriteLine($"Verified {input.Length} bytes, embedded etcd checksum and SHA-256 {digest}.");
                    }
                    break;
                case ["--fetch-etcd", var record, var output]:
                    var item = await ReadRecord(record, limit.Token);
                    var settings = await RecoveryKit.ReadDestination();
                    await Fetch(settings, item, output, limit.Token);
                    Console.WriteLine($"Saved {item.Bytes} verified bytes for deployment {item.JobId} from {DateTimeOffset.FromUnixTimeSeconds(item.Stamp):u}.");
                    break;
                default:
                    throw new SafeError("Use --verify-etcd FILE SHA256 or --fetch-etcd RECORD.json NEW_FILE with the kit on standard input.");
            }
            Console.WriteLine("Confirm cluster identity, snapshot revision, backups and quorum separately before recovery. No cluster was contacted.");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex is SafeError ? ex.Message :
                "Snapshot operation failed. Check paths, free space, kit passphrase, S3 access and recorded integrity.");
            return 1;
        }
    }

    internal static async Task<EtcdRecovery.Snapshot> ReadRecord(string path, CancellationToken ct)
    {
        await using var input = File.OpenRead(path);
        if (input.Length is 0 or > 16384) throw new SafeError("Invalid snapshot recovery record.");
        var bytes = new byte[input.Length];
        await input.ReadExactlyAsync(bytes, ct);
        return JsonSerializer.Deserialize<EtcdRecovery.Snapshot>(bytes, new JsonSerializerOptions
        {
            AllowDuplicateProperties = false,
            RespectRequiredConstructorParameters = true,
            RespectNullableAnnotations = true
        }) ?? throw new SafeError("Invalid snapshot recovery record.");
    }

    internal static async Task Fetch(BackupSettings settings, EtcdRecovery.Snapshot item, string output, CancellationToken ct)
    {
        if (settings.Stream != item.Stream || !EtcdRecovery.Matches(settings, item))
            throw new SafeError("Use the encrypted recovery kit matching this snapshot's backup stream.");
        output = Path.GetFullPath(output);
        if (Path.Exists(output)) throw new SafeError("Choose a new output file. Existing files are preserved.");
        string staging = output + "." + Guid.NewGuid().ToString("N") + ".partial";
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous
        };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var stream = new FileStream(staging, options);
        try
        {
            await using (stream)
            {
                await EtcdRecovery.Retrieve(settings, item, stream, ct);
                stream.Flush(true);
            }
            File.Move(staging, output);
        }
        catch
        {
            File.Delete(staging);
            throw;
        }
    }
}
