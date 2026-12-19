using System.Diagnostics;
using System.Text.Json;
using Manager;

internal sealed class InventoryReader(ITools inner, bool allowRoles = false) : ITools
{
    public Task<Result> Run(string tool, string[] args, CancellationToken ct, Dictionary<string, string>? env = null,
        string? cwd = null, int seconds = 120, string? input = null)
    {
        if (tool != "govc" || args[0] is not ("about" or "ls" or "collect" or "find") && !(allowRoles && args[0] == "role.ls"))
            throw new Exception("Unexpected operation while checking inventory " + args[0]);
        return inner.Run(tool, args, ct, env, cwd, seconds, input);
    }
}

internal static class ScriptChecks
{
    internal static async Task Validate(SetupScripts scripts, SetupPlan plan, CleanupPlan? cleanup)
    {
        foreach (var script in new[] { scripts.Govc, scripts.Powercli })
        {
            if (!script.Contains(plan.Principal) || !script.Contains(plan.Request.Parent.Datacenter) ||
                script.Contains("BEGIN CERTIFICATE") || script.Contains("Test!1234") ||
                VCenterSetup.Roles.Values.SelectMany(v => v).Any(privilege => !script.Contains(privilege)))
                throw new Exception("Export lost reviewed data or exposed confidential values.");
        }

        var file = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(file, scripts.Govc);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            using var process = Process.Start(new ProcessStartInfo("bash")
            {
                ArgumentList = { file, "--plan" }, UseShellExecute = false, RedirectStandardOutput = true,
                RedirectStandardInput = true
            })!;
            process.StandardInput.Close();
            var output = await process.StandardOutput.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            if (process.ExitCode != 0) throw new Exception("Offline plan failed.");
            using var document = JsonDocument.Parse(output);
            var data = document.RootElement;
            if (data.GetProperty("layout").GetProperty("principal").GetString() != plan.Principal ||
                !data.GetProperty("roles").TryGetProperty("TCM-VMs", out _) ||
                !JsonSerializer.Deserialize<CleanupItem[]?>(data.GetProperty("cleanup"), JsonSerializerOptions.Web)
                    .AsSpan().SequenceEqual(cleanup?.Items))
                throw new Exception("Export does not match the review.");
        }
        finally { File.Delete(file); }
    }
}
