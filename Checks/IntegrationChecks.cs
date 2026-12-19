using Manager;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Security.Cryptography;
using System.Text.Json;

internal static class IntegrationChecks
{
    private const string Sensitive = "synthetic-sensitive-test-value";

    internal static async Task Run(string root)
    {
        await using var services = new ServiceCollection().AddDbContextFactory<Store>(
            o => o.UseSqlite($"Data Source={root}/integrations.db")).BuildServiceProvider();
        var factory = services.GetRequiredService<IDbContextFactory<Store>>();
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.EnsureCreatedAsync();
        await IntegrationWorker.Initialize(db);
        var vault = new Vault(new EphemeralDataProtectionProvider());
        var job = new Job
        {
            Name = "example",
            Vip = "192.0.2.1",
            Status = "Complete",
            Nodes = [new("cp1", true)],
            Plan = new("example", "192.0.2.1", new(), F5Vip: "192.0.2.4", GatewayVip: "192.0.2.3"),
            Kubeconfig = vault.Seal("kubeconfig-1", Sensitive)
        };
        db.Add(job);
        db.Add(new Admin { Hash = "unused", Credentials = vault.Seal("vcenter", JsonSerializer.Serialize(new Connection("https://vc.example.invalid", "unused", "unused"))) });
        await db.SaveChangesAsync();
        var options = new IntegrationOptions("account", Sensitive, "https://f5.example.invalid", "Dedicated", string.Join(':', Enumerable.Repeat("A0", 20)));
        Task Queue(string app, IntegrationOptions o, string name = "example") => IntegrationWorker.Queue(db, vault, job.Id, app, o, name);
        var source = new IntegrationOptions(Git: new("https://git.example.invalid/team/demo.git", "main", ".", "default", "", ""));
        // Dashboard snapshots expose credential availability, never the actual kubeconfig.
        var snapshot = new Job { Name = job.Name, Vip = job.Vip, Plan = job.Plan, Status = job.Status, HasKubeconfig = true };
        GitOps.Validate(snapshot, AddOn.Get("flux-sync"), source.Git);
        await Reject(() => Queue("flux-sync", source));
        await Reject(() => Queue("argo-sync", source));
        await Reject(() => Queue("unknown", options));
        await Reject(() => Queue("f5", options, "wrong"));
        await Reject(() => Queue("f5", options with { Scope = "Common" }));
        await Reject(() => Queue("f5", options with { Target = "http://example.invalid" }));
        await Reject(() => Queue("cpi", options with { Thumbprint = "" }));
        await Queue("f5", options);
        var stored = await db.Database.SqlQueryRaw<string>("SELECT Settings AS Value FROM Integrations").SingleAsync();
        if (stored.Contains(Sensitive) || options.ToString().Contains(Sensitive)) throw new Exception("Service credentials leaked.");
        await Reject(() => Queue("f5", options));
        await Reject(() => Queue("arc", new()));
        await Reject(() => IntegrationWorker.RequireIdle(db, job.Id));
        await IntegrationWorker.PauseRestored(db);
        await IntegrationWorker.RequireIdle(db, job.Id);
        await Queue("f5", options);
        var tools = new Commands();
        using var output = new StringWriter();
        var log = new OperationLog(Path.Combine(root, "integration-log"), writer: output);
        log.Configure(new(), debug: true);
        var worker = new IntegrationWorker(factory, vault, tools, new Scratch(root), new Clients(), NullLogger<IntegrationWorker>.Instance, log);
        await worker.RunOne(default);
        var state = await db.Database.SqlQueryRaw<IntegrationState>("SELECT App,Version,Status,Message,Changed FROM Integrations").SingleAsync();
        if (state.Status != "Paused" || !state.Message.Contains("digest mismatch") || tools.Mutations != 0 ||
            await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM Integrations WHERE Settings IS NOT NULL").SingleAsync() != 0)
            throw new Exception("An unverified release could mutate infrastructure or left credentials behind.");

        var warning = log.Snapshot().Entries.Single(e => e.Area == "Integrations" && e.Level == Microsoft.Extensions.Logging.LogLevel.Warning);
        if (!state.Message.Contains(warning.Reference) || !warning.Message.Contains("digest") ||
            output.ToString().Contains(Sensitive) || output.ToString().Contains("example.invalid") || output.ToString().Contains(options.Thumbprint))
            throw new Exception("Installation diagnostics leaked configuration or lost their correlation reference.");

        if (!state.DownloadFailed || state.Message.Contains("remaining resources"))
            throw new Exception("A digest failure was described as a partial install.");
        await CheckRedirects(root, job);
        using var client = new Clients().CreateClient("");
        foreach (var name in new[] { "cpi", "csi", "gateway", "flux", "metallb", "f5", "metrics", "argo" })
        {
            var app = AddOn.Get(name) with { Sha256 = Convert.ToHexStringLower(SHA256.HashData("fixture"u8)) };
            var capture = new Commands();
            var dir = Directory.CreateTempSubdirectory();
            try
            {
                var installer = new IntegrationInstaller(capture, dir.FullName, app, default);
                await installer.Install(job, name is "cpi" or "csi" ? options with { Target = "vc.example.invalid" } : options, client);
                if (capture.Mutations == 0 || !capture.Verified ||
                    capture.Secret != (name is "cpi" or "csi" or "f5")) throw new Exception($"Missing installation checks for {name}.");
            }
            finally { dir.Delete(true); }
        }
        var falcon = AddOn.Get("falcon") with { Sha256 = Convert.ToHexStringLower(SHA256.HashData("fixture"u8)) };
        foreach (var scenario in new[] { "ok", "existing", "denied", "wait", "rollout" })
        {
            var capture = new Commands { Scenario = scenario };
            Task Install() => new IntegrationInstaller(capture, root, falcon, default).Install(job, new(), client);
            if (scenario == "ok") await Install();
            else await Reject(Install);
            if (!capture.Inspected || capture.Mutations != (scenario is "existing" or "denied" ? 0 : 1) ||
                capture.Waited != (scenario is "ok" or "wait" or "rollout") ||
                capture.Verified != (scenario is "ok" or "rollout"))
                throw new Exception($"Incorrect Falcon sequence for {scenario}.");
        }
        Console.WriteLine("PASS Falcon operator conflict, permissions, CRD establishment and rollout checks");
        await IntegrationHealthChecks.Run(db, factory, vault, job, new Scratch(root));
        Console.WriteLine("PASS integration queue, credential protection, restored pause, digest rejection and controller command sequences");
    }

    static async Task CheckRedirects(string root, Job job)
    {
        const string host = "release-assets.githubusercontent.com";
        foreach (var scenario in new[] { "ok", "other-host", "downgrade", "loop", "denied", "tls", "digest" })
        {
            var handler = new Redirect(scenario);
            using var client = new HttpClient(handler);
            var flux = AddOn.Get("flux") with { Sha256 = Convert.ToHexStringLower(SHA256.HashData("fixture"u8)) };
            var tools = new Commands();
            try
            {
                await new IntegrationInstaller(tools, root, flux, default).Install(job, new(), client);
                if (scenario != "ok" || handler.Calls != 2 || tools.Mutations != 1 || !tools.Verified)
                    throw new Exception("Unexpected Flux installation outcome.");
            }
            catch (ReleaseDownloadError error)
            {
                if (scenario == "ok" || tools.Mutations != 0 || error.Message.Contains(Sensitive) ||
                    handler.Calls != (scenario is "other-host" or "downgrade" ? 1 : 2) ||
                    scenario == "denied" && !error.Message.Contains("HTTP 403 from " + host) ||
                    scenario == "tls" && !error.Message.Contains("TLS handshake failed") ||
                    scenario == "digest" && !error.Message.Contains("digest mismatch"))
                    throw new Exception("Unsafe release redirect or misleading download failure.");
            }
        }
    }

    private sealed class Redirect(string scenario) : HttpMessageHandler
    {
        internal int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            const string host = "release-assets.githubusercontent.com";
            if (++Calls > 2 || Calls == 2 && request.RequestUri!.Host != host) throw new Exception("Unexpected release location.");
            if (Calls == 1 || scenario == "loop")
            {
                var scheme = scenario == "downgrade" ? "http" : "https";
                var domain = scenario == "other-host" ? host + ".example.invalid" : host;
                return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Found)
                {
                    Headers = { Location = new Uri($"{scheme}://{domain}/file?signature={Sensitive}") }
                });
            }
            if (scenario == "tls") throw new HttpRequestException(HttpRequestError.SecureConnectionError, Sensitive);
            return Task.FromResult(new HttpResponseMessage(scenario == "denied" ? System.Net.HttpStatusCode.Forbidden : System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(scenario == "ok" ? "fixture" : Sensitive)
            });
        }
    }

    static async Task Reject(Func<Task> action)
    {
        try { await action(); }
        catch (SafeError) { return; }
        throw new Exception("Unsafe installation accepted.");
    }

    private sealed class Clients : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Release());
    }

    private sealed class Release : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("fixture") });
    }

    private sealed class Commands : ITools
    {
        internal string? Scenario;
        internal bool Inspected, Waited;
        internal int Mutations;
        internal bool Secret, Verified;
        public Task<Result> Run(string tool, string[] args, CancellationToken ct, Dictionary<string, string>? env = null,
            string? cwd = null, int seconds = 120, string? input = null)
        {
            if (args.Any(a => a.Contains(Sensitive)) || env!.Values.Any(v => v.Contains(Sensitive))) throw new Exception("Secret in process metadata.");
            if (input?.Contains(Sensitive) == true)
            {
                if (tool != "kubectl" || JsonDocument.Parse(input).RootElement.GetProperty("kind").GetString() != "Secret")
                    throw new Exception("Secret exposed to Helm.");
                Secret = true;
            }
            if (Scenario != null)
            {
                if (args is ["get", "-f", var path, "--ignore-not-found", "-o", "name"] && path.EndsWith("falcon.yaml"))
                {
                    Inspected = true;
                    return Task.FromResult(new Result(Scenario == "denied" ? 1 : 0, Scenario == "existing" ? Sensitive : "", Sensitive));
                }
                if (args[0] == "create" && (!Inspected || tool != "kubectl" || args is not ["create", "-f", _]))
                    throw new Exception("Unexpected Falcon mutation.");
                if (args[0] == "wait")
                    Waited = Mutations == 1 && args.Contains("--for=condition=Established") &&
                        args.Count(a => a.EndsWith(".falcon.crowdstrike.com")) == 5;
                if (args[0] == "rollout" && (!Waited || !args.Contains("deployment/falcon-operator-controller-manager")))
                    throw new Exception("Unexpected Falcon rollout.");
            }
            if (args[0] is "create" or "install") Mutations++;
            if (args[0] == "rollout" || args.Contains("--wait=watcher")) Verified = true;
            if (Scenario == args[0]) return Task.FromResult(new Result(1, Sensitive, Sensitive));
            var output = args[1] switch
            {
                "--raw=/version" => """{"major":"1","minor":"37"}""",
                "can-i" => "yes",
                "nodes" => "vsphere://synthetic",
                _ => ""
            };
            return Task.FromResult(new Result(0, output, ""));
        }
    }
}
