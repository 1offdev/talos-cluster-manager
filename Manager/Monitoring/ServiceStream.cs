using System.Text;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;

namespace Manager;

internal interface IServiceStream
{
    Task Follow(string[] args, string dir, Action<string> receive, CancellationToken ct);
}

public sealed partial class Tools : IServiceStream
{
    async Task IServiceStream.Follow(string[] args, string dir, Action<string> receive, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var info = Prepare(Toolchain.Current.Resolve("talosctl"), args, null, dir);
        using var process = Start(info, "talosctl");
        process.StandardInput.Close();
        // Diagnostics from stderr are deliberately discarded, including exit errors.
        var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
        try
        {
            await ReadBounded(process.StandardOutput, receive, ct);
            await process.WaitForExitAsync(ct);
            if (process.ExitCode != 0) throw new SafeError("The Talos service log stream failed.");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
            try { await drain; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
    }

    internal static async Task ReadBounded(TextReader reader, Action<string> receive, CancellationToken ct)
    {
        var buffer = new char[4096];
        var line = new StringBuilder();
        bool tooLong = false;
        void Finish()
        {
            if (line.Length != 0) receive(tooLong ? "omitted" : line.ToString());
            line.Clear();
            tooLong = false;
        }
        while (await reader.ReadAsync(buffer.AsMemory(), ct) is int count && count != 0)
        {
            ct.ThrowIfCancellationRequested();
            for (int i = 0; i < count; i++)
            {
                if (buffer[i] == '\n') Finish();
                else if (line.Length < 8192) line.Append(buffer[i]);
                else tooLong = true;
            }
        }
        Finish();
    }
}

public partial class ConsoleService
{
    public async Task FollowLogs(int id, string machine, string service, Func<ServiceLine[], Task> receive, CancellationToken ct)
    {
        async Task ValidateAccess(CancellationToken token)
        {
            await using var db = await Authorized(id, ClusterAction.Logs);
            if (!await db.Jobs.AnyAsync(j => j.Id == id && j.Status == "Complete", token))
                throw new SafeError("The deployment is no longer active.");
        }
        await ValidateAccess(ct);
        await observations.Follow(id, machine, service, ValidateAccess, receive, ct);
    }
}

public sealed partial class ObservationMonitor
{
    private readonly SemaphoreSlim liveStreams = new(4);

    internal async Task Follow(int id, string machine, string service, Func<CancellationToken, Task> authorize,
        Func<ServiceLine[], Task> receive, CancellationToken ct)
    {
        if (tools is not IServiceStream stream) throw new SafeError("Streaming is unavailable.");
        await using var db = await factory.CreateDbContextAsync(ct);
        var job = await Load(db, id, ct);
        var node = job.Nodes.SingleOrDefault(n => n.Name == machine && !n.Removed && !n.Removing);
        if (node == null || !SupportedLogs(node).Contains(service))
            throw new SafeError("Choose a supported Talos service on an active node.");
        if (!await liveStreams.WaitAsync(0, ct)) throw new SafeError("Four streams are already open.");
        try
        {
            var dir = DirectoryForProbe();
            try
            {
                if (!await WriteConfig(job, dir, "talosconfig", job.Talosconfig, ct))
                    throw new SafeError("Talos credentials unavailable.");
                string[] args = ["logs", service, "--tail", "20", "--follow", .. Targets(job.Nodes, [node])];
                await Pump(stream, args, dir, authorize, receive, TimeSpan.FromSeconds(1), ct);
            }
            finally { Directory.Delete(dir, true); }
        }
        finally { liveStreams.Release(); }
    }

    internal static async Task Pump(IServiceStream stream, string[] args, string dir, Func<CancellationToken, Task> authorize,
        Func<ServiceLine[], Task> receive, TimeSpan interval, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(5));
        var token = limit.Token;
        var channel = Channel.CreateBounded<ServiceLine>(new BoundedChannelOptions(80)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = true
        });
        // Only a fixed vocabulary can enter the queue, even while the browser is slow.
        var process = stream.Follow(args, dir, line =>
        {
            if (ParseLog(line).FirstOrDefault() is { } entry) channel.Writer.TryWrite(entry);
        }, token);
        try
        {
            using var timer = new PeriodicTimer(interval);
            while (await timer.WaitForNextTickAsync(token))
            {
                // Recheck before every delivery, even when idle, so revocation
                // terminates the process without waiting for another log line.
                await authorize(token);
                List<ServiceLine> batch = [];
                while (batch.Count < 80 && channel.Reader.TryRead(out var item)) batch.Add(item);
                if (batch.Count != 0) await receive(batch.ToArray()).WaitAsync(token);
                if (process.IsCompleted)
                {
                    await process;
                    break;
                }
            }
        }
        finally
        {
            await limit.CancelAsync();
            try { await process; }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
    }
}
