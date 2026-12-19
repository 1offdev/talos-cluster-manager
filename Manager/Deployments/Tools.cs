using System.ComponentModel;
using System.Diagnostics;

namespace Manager;

internal sealed class ToolTimeout(string message) : SafeError(message);

public sealed partial class Tools : ITools
{
    static Process Start(ProcessStartInfo info, string tool)
    {
        try
        {
            return Process.Start(info) ?? throw new SafeError($"Could not start {tool}. Check installation.");
        }
        catch (Win32Exception e)
        {
            throw new SafeError($"Could not start {tool} (OS error {e.NativeErrorCode}). Check execute permissions and CPU architecture. Check the manager toolset.");
        }
    }

    public Task<Result> Run(string tool, string[] args, CancellationToken ct, Dictionary<string, string>? env = null, string? cwd = null, int seconds = 120, string? input = null)
        => Execute(Toolchain.Current.Resolve(tool), tool, args, ct, env, cwd, seconds, input);

    public Task<Result> RunStreaming(string tool, string[] args, CancellationToken ct, string cwd, int seconds, Func<string, Task> onLine)
        => Execute(Toolchain.Current.Resolve(tool), tool, args, ct, cwd: cwd, seconds: seconds, onLine: onLine);

    private static ProcessStartInfo Prepare(string executable, string[] args, Dictionary<string, string>? env, string? cwd)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            WorkingDirectory = cwd ?? home
        };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        info.Environment.Clear();
        info.Environment["HOME"] = home;
        foreach (var key in new[] { "HTTPS_PROXY", "HTTP_PROXY", "NO_PROXY", "https_proxy", "http_proxy", "no_proxy", "SSL_CERT_FILE", "SSL_CERT_DIR", "PATH" })
            info.Environment[key] = Environment.GetEnvironmentVariable(key);
        if (env != null) foreach (var pair in env) info.Environment[pair.Key] = pair.Value;
        return info;
    }

    internal static async Task<Result> Execute(string executable, string tool, string[] args, CancellationToken ct,
        Dictionary<string, string>? env = null, string? cwd = null, int seconds = 120, string? input = null, Func<string, Task>? onLine = null)
    {
        var info = Prepare(executable, args, env, cwd);
        using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timer.CancelAfter(TimeSpan.FromSeconds(seconds));
        var token = timer.Token;
        token.ThrowIfCancellationRequested();
        using var process = Start(info, tool);
        try
        {
            if (onLine != null)
            {
                process.StandardInput.Close();
                var discard = process.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
                var buffer = new char[4096];
                var line = new System.Text.StringBuilder();
                while (await process.StandardOutput.ReadAsync(buffer, token) is int count && count > 0)
                {
                    for (var i = 0; i < count; i++)
                    {
                        if (buffer[i] == '\n')
                        {
                            if (line.Length <= 512) await onLine(line.ToString().TrimEnd('\r'));
                            line.Clear();
                        }
                        else if (line.Length <= 512) line.Append(buffer[i]);
                    }
                }
                if (line.Length is > 0 and <= 512) await onLine(line.ToString());
                await process.WaitForExitAsync(token);
                await discard;
                return new(process.ExitCode, "", "");
            }
            var output = process.StandardOutput.ReadToEndAsync(token);
            var error = process.StandardError.ReadToEndAsync(token);
            if (input != null) await process.StandardInput.WriteAsync(input.AsMemory(), token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(token);
            return new(process.ExitCode, await output, await error);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ToolTimeout($"{tool} timed out after {seconds} seconds. Check connectivity and remote tasks.");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
    }
}
