using Microsoft.AspNetCore.Antiforgery;
using Microsoft.EntityFrameworkCore;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;

namespace Manager;

internal sealed class DashboardControl
{
    private readonly SemaphoreSlim gate = new(1);
    private Stream? input;

    internal void Attach(Stream stream) => Volatile.Write(ref input, stream);
    internal void Detach() => Volatile.Write(ref input, null);

    internal async Task<bool> Switch(string action, CancellationToken ct)
    {
        // Only fixed TUI navigation sequences. In particular, Enter could open sensitive resource YAML.
        var key = action switch
        {
            "summary" => "\u001bOP",
            "monitor" => "\u001bOQ",
            "resources" => "\u001bOR",
            "home" => "\u001bOH",
            "end" => "\u001bOF",
            "pageUp" => "\u001b[5~",
            "pageDown" => "\u001b[6~",
            "up" => "\u001bOA",
            "down" => "\u001bOB",
            _ => null
        };
        if (key == null || !await gate.WaitAsync(0, ct)) return false;
        try
        {
            var stream = Volatile.Read(ref input);
            if (stream == null) return false;
            await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(key), ct);
            await stream.FlushAsync(ct);
            return true;
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or OperationCanceledException) { return false; }
        finally { gate.Release(); }
    }
}

internal interface IDashboardStream
{
    Task Display(string dir, string address, DashboardControl control, Func<ReadOnlyMemory<byte>, Task> send, CancellationToken ct);
}

public sealed partial class Tools : IDashboardStream
{
    async Task IDashboardStream.Display(string dir, string address, DashboardControl control, Func<ReadOnlyMemory<byte>, Task> send, CancellationToken ct)
    {
        // script provides the controlling PTY required by the native dashboard. No recording,
        // command text from the client, or browser input is passed to the shell.
        const string command = """
            /bin/stty rows 40 cols 120 || exit 1
            exec "$TCM_CLI" dashboard --talosconfig talosconfig --endpoints "$TCM_NODE" --nodes "$TCM_NODE" --update-interval 3s
            """;
        string[] args = OperatingSystem.IsMacOS()
            ? ["-q", "/dev/null", "/bin/sh", "-c", command]
            : ["-qefc", command, "/dev/null"];
        var info = Prepare("/usr/bin/script", args, new()
        {
            ["HOME"] = dir,
            ["TERM"] = "xterm-256color",
            ["LANG"] = "en_US.UTF-8",
            ["SHELL"] = "/bin/sh",
            ["TCM_CLI"] = Toolchain.Current.Resolve("talosctl"),
            ["TCM_NODE"] = address
        }, dir);
        ct.ThrowIfCancellationRequested();
        using var process = Start(info, "Dashboard terminal");
        var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
        try
        {
            var buffer = new byte[16384];
            var screen = false;
            // Ignore startup diagnostics until the TUI enters its alternate screen.
            using var startup = new MemoryStream();
            while (await process.StandardOutput.BaseStream.ReadAsync(buffer, ct) is int count && count > 0)
            {
                if (!screen)
                {
                    startup.Write(buffer, 0, count);
                    var data = startup.ToArray();
                    var offset = data.AsSpan().IndexOf("\u001b[?1049h"u8);
                    if (offset < 0)
                    {
                        if (data.Length > 32768) break;
                        continue;
                    }
                    screen = true;
                    control.Attach(process.StandardInput.BaseStream);
                    await send(data.AsMemory(offset));
                }
                else await send(buffer.AsMemory(0, count));
            }
        }
        finally
        {
            control.Detach();
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
            try { await drain; }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
    }
}

internal static class TalosDashboard
{
    internal const int PageSize = 6;
    private static readonly SemaphoreSlim Viewers = new(3);

    private sealed record Viewer(int Job, string Session, DashboardControl[] Controls);
    private static readonly ConcurrentDictionary<Guid, Viewer> Active = new();

    internal static async Task<IResult> Navigate(int id, HttpContext context, Sessions sessions, IAntiforgery csrf, CancellationToken ct)
    {
        var request = context.Request;
        if (!sessions.CanUseTerminal(context.User) || request.ContentLength is not (> 0 and <= 4096)
            || !request.HasFormContentType || !await csrf.IsRequestValidAsync(context)) return Results.Forbid();
        var form = await request.ReadFormAsync(ct);
        if (!Guid.TryParse(form["viewer"], out var token) || !Active.TryGetValue(token, out var viewer) ||
            viewer.Job != id || viewer.Session != context.User.FindFirst("session")?.Value)
            return Results.NotFound();
        if (!int.TryParse(form["index"], out var index) || index < 0 || index >= viewer.Controls.Length)
            return Results.BadRequest();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(2));
        return await viewer.Controls[index].Switch(form["action"].ToString(), limit.Token)
            ? Results.NoContent() : Results.Conflict();
    }

    internal static bool Available(Job job) => job.Status is not ("Destroyed" or "Destroying" or "Teardown queued" or "Stopping teardown")
        && (job.HasTalosconfig || job.Talosconfig != null) && Nodes(job).Length > 0;

    internal static Node[] Nodes(Job job) => job.Nodes.Where(n => !n.Removed && !n.Removing &&
        IPAddress.TryParse(n.Ip, out var ip) && ip.GetAddressBytes().Length == 4 && ip.ToString() == n.Ip).ToArray();

    internal static async Task Run(int id, HttpContext context, Sessions sessions, IAntiforgery csrf,
        IDbContextFactory<Store> factory, Vault vault, Scratch scratch, ITools tools, IHostApplicationLifetime lifetime)
    {
        var request = context.Request;
        var response = context.Response;
        if (!sessions.CanUseTerminal(context.User) || request.ContentLength is not (> 0 and <= 4096)
            || !request.HasFormContentType || !await csrf.IsRequestValidAsync(context))
        {
            response.StatusCode = 403;
            return;
        }
        var aborted = context.RequestAborted;
        var form = await request.ReadFormAsync(aborted);
        if (tools is not IDashboardStream stream || OperatingSystem.IsWindows() ||
            tools is Tools && !File.Exists("/usr/bin/script"))
        {
            response.StatusCode = 503;
            return;
        }
        await using var db = await factory.CreateDbContextAsync(aborted);
        var job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == id, aborted);
        if (job == null || !Available(job) || !int.TryParse(form["offset"], out var offset) ||
            offset < 0 || offset >= Nodes(job).Length || offset % PageSize != 0)
        {
            response.StatusCode = 409;
            return;
        }
        var nodes = Nodes(job).Skip(offset).Take(PageSize).ToArray();
        var selected = form["selected"].ToString();
        if (selected.Length > 0) nodes = nodes.Where(n => n.Name == selected).ToArray();
        if (nodes.Length == 0 || !form["node"].SequenceEqual(nodes.Select(n => n.Name)) ||
            !form["address"].SequenceEqual(nodes.Select(n => n.Ip)))
        {
            response.StatusCode = 409;
            return;
        }
        if (!await Viewers.WaitAsync(0, aborted))
        {
            response.StatusCode = 429;
            return;
        }
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(aborted, lifetime.ApplicationStopping);
        limit.CancelAfter(TimeSpan.FromHours(1));
        var ct = limit.Token;
        var dir = Path.Combine(scratch.Root, "talos-job-dashboard-" + Guid.NewGuid().ToString("N"));
        using var writer = new SemaphoreSlim(1);
        var token = Guid.NewGuid();
        var controls = nodes.Select(_ => new DashboardControl()).ToArray();
        try
        {
            Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await File.WriteAllTextAsync(Path.Combine(dir, "talosconfig"), vault.Open("talosconfig-" + id, job.Talosconfig!), ct);
            await Audit.Write(db, context.User.Identity!.Name!, "Terminal", $"Opened Talos dashboard for {nodes.Length} nodes", id);
            response.ContentType = "application/x-ndjson";
            response.Headers["X-Accel-Buffering"] = "no";
            Active[token] = new(id, context.User.FindFirst("session")!.Value, controls);
            response.Headers["Dashboard-Viewer"] = token.ToString();
            await response.StartAsync(ct);
            var guard = Guard();
            try { await Task.WhenAll(nodes.Select(Display)); }
            finally { await limit.CancelAsync(); await guard; }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            Active.TryRemove(token, out _);
            Viewers.Release();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }

        async Task Guard()
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
                while (await timer.WaitForNextTickAsync(ct))
                {
                    if (!sessions.CanUseTerminal(context.User) ||
                        sessions.ClusterAdmin(context.User) && !await db.Current(context.User).AnyAsync(a => a.ClusterAdmin, ct) ||
                        !await db.Jobs.AnyAsync(j => j.Id == id &&
                        j.Resources == job.Resources && j.Talosconfig == job.Talosconfig && j.Status != "Destroyed" &&
                        !j.Status.StartsWith("Teardown") && j.Status != "Destroying" && j.Status != "Stopping teardown", ct)) break;
                    await Send(-1, default);
                }
            }
            catch (Exception) { /* Fail closed on disconnect or unavailable session state. */ }
            finally { await limit.CancelAsync(); }
        }

        async Task Display(Node node, int index)
        {
            try { await stream.Display(dir, node.Ip!, controls[index], bytes => Send(index, bytes), ct); }
            catch (Exception) { /* Never expose process errors or signed configuration. */ }
            if (!ct.IsCancellationRequested) await Send(index, default);
        }

        async Task Send(int index, ReadOnlyMemory<byte> bytes)
        {
            await writer.WaitAsync(ct);
            try
            {
                if (!sessions.CanUseTerminal(context.User)) { await limit.CancelAsync(); return; }
                await response.WriteAsync(JsonSerializer.Serialize(new { index, bytes }) + "\n", ct);
                await response.Body.FlushAsync(ct);
            }
            finally { writer.Release(); }
        }
    }
}
