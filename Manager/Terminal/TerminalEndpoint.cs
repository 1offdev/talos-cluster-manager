using Microsoft.AspNetCore.Antiforgery;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace Manager;

public partial class ConsoleService
{
    private static IQueryable<int> Installed(Store db, string app) =>
        db.Database.SqlQuery<int>($"SELECT JobId AS Value FROM Integrations WHERE App={app} AND Status='Installed'");

    internal async Task<string[]> TerminalCenters()
    {
        if (!sessions.CanUseTerminal(await Principal())) throw new SafeError("Administrator access required.");
        await using var db = await factory.CreateDbContextAsync();
        return vault.Connections(await db.Admins.SingleAsync()).Select(c => c.Url).ToArray();
    }

    internal async Task<(int Id, string Name, bool Flux, bool Argo)[]> TerminalClusters()
    {
        if (!sessions.CanUseTerminal(await Principal())) throw new SafeError("Administrator access required.");
        await using var db = await factory.CreateDbContextAsync();
        var rows = await db.Jobs.Where(j => j.Status == "Complete").OrderBy(j => j.Name)
            .Select(j => new { j.Id, j.Name }).ToArrayAsync();
        var flux = await Installed(db, "flux").ToHashSetAsync();
        var argo = await Installed(db, "argo").ToHashSetAsync();
        return rows.Select(j => (j.Id, j.Name, flux.Contains(j.Id), argo.Contains(j.Id))).ToArray();
    }

    internal async Task RunTerminal(System.Security.Claims.ClaimsPrincipal user, TerminalCommand command, int cluster, string center, ITools runner,
        string dir, CancellationToken ct)
    {
        if (!sessions.CanUseTerminal(user)) throw new SafeError("Session expired.");
        await using var db = await factory.CreateDbContextAsync(ct);
        Job? job = null;
        var args = command.Args;
        Dictionary<string, string> env = new();
        Connection? connection = null;
        if (command.Target == TerminalTarget.Center)
        {
            if (cluster != 0)
            {
                job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == cluster && j.Status == "Complete", ct)
                    ?? throw new SafeError("Choose a completed cluster in the Target menu above the terminal, then press ↑ and Enter to retry.");
                connection = vault.Read(await db.Admins.SingleAsync(ct), job.Plan.VCenter);
            }
            else
            {
                if (center == "") throw new SafeError("Choose a saved vCenter first.");
                connection = vault.Read(await db.Admins.SingleAsync(ct), center);
            }
        }
        if (command.Target is TerminalTarget.Cluster or TerminalTarget.Controls)
        {
            job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == cluster && j.Status == "Complete", ct)
                ?? throw new SafeError("Choose a completed cluster in the Target menu above the terminal, then press ↑ and Enter to retry.");
            if (command.Tool is "flux" or "argocd" &&
                !await Installed(db, command.Tool == "flux" ? "flux" : "argo").ContainsAsync(cluster, ct))
                throw new SafeError("This GitOps controller is not installed through the manager on this cluster.");
            var isTalos = command.Tool == "talosctl";
            var kind = isTalos ? "talosconfig" : "kubeconfig";
            var encrypted = (isTalos ? job.Talosconfig : job.Kubeconfig) ??
                throw new SafeError($"This cluster has no {kind}. Check configuration recovery.");
            var path = Path.Combine(dir, kind);
            await File.WriteAllTextAsync(path, vault.Open(kind + "-" + job.Id, encrypted), ct);
            if (isTalos)
            {
                var nodes = job.Nodes.Where(n => !n.Removed && !n.Removing).ToArray();
                var targets = nodes.Where(n => n.Control || command.Target != TerminalTarget.Controls);
                args = [.. args, .. ObservationMonitor.Targets(nodes, targets)];
            }
            else env["KUBECONFIG"] = path;
        }
        await Audit.Write(db, user.Identity!.Name!, "Terminal", "Requested " + command.Label, job?.Id);
        if (!sessions.CanUseTerminal(user)) throw new SafeError("Session expired.");
        if (command.Tool == "argocd" && args[0] != "version")
        {
            var setup = await machineTools.Run("kubectl", ["config", "set-context", "--current", "--namespace=argocd"], ct, env, dir);
            if (setup.Code != 0) throw new SafeError("Cannot select the Argo CD namespace in the temporary configuration.");
            args = [.. args, "--core"];
        }
        if (connection != null)
            await new Govc(runner, connection, ct).Run(args);
        else if ((await runner.Run(command.Tool, args, ct, env, dir)).Code != 0)
            throw new SafeError("Command failed. Check the target, permissions and API availability.");
    }
}

internal static class TerminalEndpoint
{
    private static readonly SemaphoreSlim Slots = new(8);

    internal static async Task Run(HttpContext context, ConsoleService service, Sessions sessions,
        IAntiforgery csrf, Scratch scratch, ArtifactStore artifacts)
    {
        var response = context.Response;
        var request = context.Request;
        var aborted = context.RequestAborted;
        if (!sessions.CanUseTerminal(context.User) || request.ContentLength is not (> 0 and <= 8192) ||
            !request.HasFormContentType || !await csrf.IsRequestValidAsync(context))
        {
            response.StatusCode = 403;
            return;
        }
        var form = await request.ReadFormAsync(aborted);
        var command = TerminalCommand.Parse(form["line"].ToString());
        if (command == null || !int.TryParse(form["cluster"], out var cluster))
        {
            response.StatusCode = 400;
            return;
        }
        if (!await Slots.WaitAsync(0, aborted))
        {
            response.StatusCode = 429;
            return;
        }
        response.ContentType = "application/x-ndjson";
        response.Headers["X-Accel-Buffering"] = "no";
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        limit.CancelAfter(TimeSpan.FromMinutes(5));
        var user = context.User;
        await using var revocation = new Timer(_ =>
        {
            if (!sessions.CanUseTerminal(user)) limit.Cancel();
        }, null, 1000, 1000);
        var dir = Path.Combine(scratch.Root, "talos-job-terminal-" + Guid.NewGuid().ToString("N"));
        async Task Emit(string text)
        {
            if (!sessions.CanUseTerminal(user)) throw new SafeError("Session expired.");
            await response.WriteAsync(JsonSerializer.Serialize(new { text }) + "\n", limit.Token);
        }
        string? error = null;
        try
        {
            if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
            Directory.CreateDirectory(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            await service.RunTerminal(user, command, cluster, form["center"].ToString(), new Tools.TerminalRunner(dir, Emit, artifacts), dir, limit.Token);
        }
        catch (SafeError ex) { error = ex.Message; }
        catch (OperationCanceledException) { error = "Session expired or five-minute command limit reached."; }
        catch (Exception) { error = "Terminal unavailable. Check the managed tools and configuration."; }
        finally
        {
            Slots.Release();
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
        if (!aborted.IsCancellationRequested)
            await response.WriteAsync(JsonSerializer.Serialize(new { done = true, error }) + "\n", aborted);
    }
}

public sealed partial class Tools
{
    internal sealed class TerminalRunner(string directory, Func<string, Task> emit, ArtifactStore? artifacts = null) : ITools
    {
        public async Task<Result> Run(string tool, string[] args, CancellationToken ct,
            Dictionary<string, string>? env = null, string? cwd = null, int seconds = 120, string? input = null)
        {
            var path = tool is "flux" or "argocd"
                ? await Toolchain.Current.GitOpsClient(tool, ct, artifacts: artifacts) : Toolchain.Current.Resolve(tool);
            var info = Prepare(path, args, env, directory);
            info.Environment["HOME"] = directory;
            info.Environment["NO_COLOR"] = "1";
            ct.ThrowIfCancellationRequested();
            using var process = Start(info, tool);
            process.StandardInput.Close();
            var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, ct);
            try
            {
                var buffer = new char[16384];
                var remaining = 4 * 1024 * 1024;
                int count;
                while ((count = await process.StandardOutput.ReadAsync(buffer.AsMemory(), ct)) != 0)
                {
                    remaining -= count;
                    if (remaining < 0) throw new SafeError("Output limit reached. Narrow your query.");
                    await emit(new string(buffer, 0, count));
                }
                await process.WaitForExitAsync(ct);
                return new(process.ExitCode, "", "");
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
    }
}
