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
        await IntegrationHealthChecks.Run(db, factory, vault, job, new Scratch(root));
        Console.WriteLine("PASS integration queue, credential protection, restored pause, digest rejection and controller command sequences");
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
            if (args[0] is "create" or "install") Mutations++;
            if (args[0] == "rollout" || args.Contains("--wait=watcher")) Verified = true;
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
