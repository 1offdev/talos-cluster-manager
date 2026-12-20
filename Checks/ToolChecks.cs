using Manager;
using System.Net;
using System.Net.Sockets;

static class ToolChecks
{
    public static async Task Run()
    {
        // https://kubernetes.io/releases/version-skew-policy/#kubectl
        var client = Version.Parse(Toolchain.Current.Pin("kubectl").Version);
        foreach (var server in Release.Kubernetes.Select(Version.Parse))
            if (server.Major != client.Major || Math.Abs(server.Minor - client.Minor) > 1)
                throw new Exception($"kubectl {client} exceeds the supported minor version skew for Kubernetes {server}.");
        await VerifyLookup();
        await VerifyCommands();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var env = new Dictionary<string, string>
        {
            ["GOVC_URL"] = $"https://{listener.LocalEndpoint}/sdk",
            ["GOVC_USERNAME"] = "test",
            ["GOVC_PASSWORD"] = "sensitive-value",
            ["GOVC_PERSIST_SESSION"] = "false"
        };
        var tools = new Tools();
        try
        {
            await tools.Run("govc", ["about"], default, env, seconds: 1);
            throw new Exception("Process should time out");
        }
        catch (SafeError e) when (e.Message.Contains("timed out") && !e.Message.Contains("sensitive-value")) { }
        using var stop = new CancellationTokenSource(250);
        try
        {
            await tools.Run("govc", ["about"], stop.Token, env, seconds: 5);
            throw new Exception("Process should cancel");
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Console.WriteLine("PASS real child timeout, cancellation and safe errors");
    }

    static async Task VerifyCommands()
    {
        var tools = new Tools();
        async Task Help(string tool, string command, params string[] flags)
        {
            var result = await tools.Run(tool, [command, "--help"], default, seconds: 10);
            if (result.Code != 0 || flags.Any(flag => !result.Output.Contains(flag)))
                throw new Exception($"Check {tool} {command} flags against the candidate CLI.");
        }
        await Help("talosctl", "upgrade", "--drain", "--drain-timeout", "--wait", "--timeout", "--image", "--progress");
        await Help("talosctl", "rollback", "--nodes", "--talosconfig");
        await Help("talosctl", "health", "--control-plane-nodes", "--worker-nodes", "--wait-timeout");
        await Help("kubectl", "drain", "--ignore-daemonsets", "--timeout");
        await Help("kubectl", "wait", "--for", "--timeout");
        Console.WriteLine("PASS CLI health, upgrade, rollback, drain and readiness flags");
    }

    sealed class Corrupt : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("incomplete download") });
    }

    static async Task VerifyLookup()
    {
        var home = Directory.CreateTempSubdirectory("tool-check-");
        try
        {
            var missing = new Toolchain(home.FullName);
            await missing.Prepare(false, false, default);
            if (missing.Ready || missing.Problem?.Contains("Missing managed govc") != true)
                throw new Exception("Missing managed tool fell through to PATH.");

            var test = new Toolchain(home.FullName);
            Directory.CreateDirectory(test.Root);
            foreach (var pin in test.Pins)
            {
                var source = Toolchain.Current.Resolve(pin.Name);
                File.Copy(source, Path.Combine(test.Root, pin.Name));
                var probe = await Tools.Execute(source, pin.Name, pin.Probe, default, seconds: 10);
                if (pin.Parse(probe.Output) != pin.Version || pin.Parse(probe.Output.Replace(pin.Version, pin.Version + "-rc1")) != null)
                    throw new Exception("Version check did not distinguish a prerelease.");
            }
            await test.Prepare(false, false, default);
            var saved = test.Resolve("govc");
            using var client = new HttpClient(new Corrupt());
            var repair = new Toolchain(home.FullName);
            await repair.Prepare(true, true, default, client);
            if (repair.Problem?.Contains("SHA-256") != true || !File.Exists(saved) || Directory.GetDirectories(test.Root).Length != 0)
                throw new Exception("Corrupt download replaced the previous installation or left temporary data.");
            Directory.Move(test.Root, test.LegacyRoot);
            var migrated = new Toolchain(home.FullName);
            await migrated.Prepare(true, false, default, client);
            if (!migrated.Ready || !File.Exists(Path.Combine(test.LegacyRoot, "helm")))
                throw new Exception("Private offline tool migration failed.");
            var restart = new Toolchain(home.FullName);
            await restart.Prepare(false, false, default);
            if (!restart.Ready) throw new Exception(restart.Problem);
            File.Delete(saved);
            File.WriteAllText(saved, "modified");
            try { restart.Resolve("govc"); throw new Exception("Changed tool accepted."); }
            catch (SafeError) { }
            var bad = new Toolchain(home.FullName);
            await bad.Prepare(false, false, default);
            if (bad.Ready || bad.Problem?.Contains("SHA-256") != true) throw new Exception("Tampered binary accepted.");
            File.Delete(saved);
            File.CreateSymbolicLink(saved, Toolchain.Current.Resolve("govc"));
            var linked = new Toolchain(home.FullName);
            await linked.Prepare(false, false, default);
            if (linked.Ready || linked.Problem?.Contains("regular") != true) throw new Exception("Linked binary accepted.");
            Console.WriteLine("PASS managed versions, no PATH fallback, download integrity, restart, tamper and symlink rejection");
        }
        finally { home.Delete(true); }
    }
}
