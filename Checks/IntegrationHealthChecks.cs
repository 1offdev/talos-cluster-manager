using Manager;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using System.Text.Json.Nodes;

internal static class IntegrationHealthChecks
{
    private const string Sensitive = "synthetic-confidential-output";
    private static readonly string Commit = new('a', 40);
    private static readonly string Other = new('b', 40);

    internal static async Task Run(Store db, IDbContextFactory<Store> factory, Vault vault, Job job, Scratch scratch)
    {
        CheckControllerParsing(job.Plan);
        var options = new IntegrationOptions(Target: "gateway.example.invalid", Scope: "edge-tls");
        var storage = new IntegrationOptions(Scope: "Synthetic policy");
        var abort = CancellationToken.None;
        Task Queue(string app, IntegrationOptions settings) => IntegrationWorker.Queue(db, vault, job.Id, app, settings, job.Name);
        await Reject(() => Queue("storage", storage));
        await Reject(() => Queue("listener", options));
        await db.Database.ExecuteSqlRawAsync("DELETE FROM Integrations");
        foreach (var app in new[] { "gateway", "metallb", "csi", "flux-sync", "argo-sync" })
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO Integrations(JobId,App,Status,Version,Message,Changed) VALUES ({job.Id},{app},'Installed','1','fixture',1)
                """);
        await Reject(() => Queue("storage", new(Scope: " ")));
        await Reject(() => Queue("listener", options with { Target = "https://gateway.example.invalid" }));
        await Reject(() => Queue("listener", options with { Scope = "--token" }));

        var commands = new Fixture(job.Plan);
        var monitor = new ObservationMonitor(factory, commands, vault, scratch, new ClusterMonitor(factory, scratch, commands, vault));
        var sample = new IntegrationState("flux-sync", "1", "Installed", "fixture", 1);
        if (await monitor.ScanIntegrations(job.Id, abort) != false || monitor.LatestIntegration(job.Id, sample)?.State != "Healthy")
            throw new Exception("Background integration monitoring did not observe an installed controller.");
        if (monitor.LatestIntegration(job.Id, sample with { Status = "Running" }) != null)
            throw new Exception("A retry reused a stale sample.");
        commands.Unavailable = true;
        if (await monitor.ScanIntegrations(job.Id, abort) != true || monitor.LatestIntegration(job.Id, sample)?.State != "Unavailable" ||
            monitor.LatestIntegration(job.Id, sample with { App = "argo-sync" })?.State != "Healthy")
            throw new Exception("Failed Flux reads affected independent controllers or missed an alert.");
        commands.Unavailable = false;
        monitor.ForgetInactiveIntegrations([]);
        if (monitor.LatestIntegration(job.Id, sample) != null) throw new Exception("Inactive cluster still sampled.");
        using var client = new HttpClient(new RejectRequests());
        async Task Install(string app, IntegrationOptions settings)
        {
            var installer = new IntegrationInstaller(commands, scratch.Root, AddOn.Get(app), abort);
            await installer.Install(job, settings, client);
        }
        commands.InvalidPool = true;
        await Reject(() => Install("listener", options));
        commands.InvalidPool = false;
        commands.ExistingRoute = true;
        await Reject(() => Install("listener", options));
        commands.ExistingRoute = false;
        commands.MoreGateways = true;
        await Reject(() => Install("listener", options));
        commands.MoreGateways = false;
        commands.DenyAdmission = true;
        await Reject(() => Install("listener", options));
        await Reject(() => Install("storage", storage));
        if (commands.Writes.Count != 0) throw new Exception("Admission failure left partial changes.");
        commands.DenyAdmission = false;
        await Install("listener", options);
        await Install("storage", storage);
        if (!commands.Writes.Keys.SequenceEqual(["GatewayClass", "Gateway", "StorageClass"]))
            throw new Exception("Unexpected infrastructure change.");
        var spec = commands.Writes["Gateway"]["spec"]!;
        if ((string?)spec["infrastructure"]!["annotations"]!["metallb.io/loadBalancerIPs"] != job.Plan.GatewayVip ||
            (string?)spec["listeners"]![0]!["tls"]!["certificateRefs"]![0]!["name"] != "edge-tls" ||
            (string?)spec["listeners"]![0]!["allowedRoutes"]!["namespaces"]!["from"] != "Same")
            throw new Exception("Listener exceeds the reviewed scope.");
        if ((string?)commands.Writes["StorageClass"]["parameters"]!["storagepolicyname"] != "Synthetic policy" ||
            commands.Writes["StorageClass"]["metadata"]!["annotations"] != null)
            throw new Exception("Storage settings differ from the reviewed policy.");
        var changed = await IntegrationProbe.Read(commands, scratch.Root, job.Plan, AddOn.Get("listener"), abort,
            options with { Target = "other.example.invalid" });
        if (changed.State != "Degraded") throw new Exception("Unexpected listener hostname marked healthy.");
        commands.WrongAddress = true;
        var unhealthy = await IntegrationProbe.Read(commands, scratch.Root, job.Plan, AddOn.Get("listener"), abort);
        if (unhealthy.State != "Degraded") throw new Exception("Unexpected VIP marked healthy.");
        Console.WriteLine("PASS integration health, GitOps revisions, stale and unavailable status, gateway isolation and storage policy");
    }

    private static async Task Reject(Func<Task> action)
    {
        try { await action(); }
        catch (SafeError) { return; }
        throw new Exception("Unsafe service configuration accepted.");
    }

    private static void CheckControllerParsing(Plan plan)
    {
        void Expect(string app, string body, string state)
        {
            var health = IntegrationProbe.Parse(app, plan, body);
            if (health.State != state || health.Detail.Contains(Sensitive))
                throw new Exception($"Unexpected {app} health. Expected {state}, got {health.State}.");
        }
        Expect("argo-sync", Argo(plan), "Healthy");
        Expect("argo-sync", Argo(plan, sync: "OutOfSync"), "Out of sync");
        Expect("argo-sync", Argo(plan, sync: Sensitive), "Unknown");
        Expect("argo-sync", Argo(plan, minutes: -15), "Stale");
        Expect("flux-sync", Flux(plan), "Healthy");
        Expect("flux-sync", Flux(plan, applied: Other), "Out of sync");
        Expect("flux-sync", Flux(plan, applied: Sensitive), "Unknown");
        Expect("flux-sync", Flux(plan, suspended: true), "Suspended");
        Expect("flux-sync", Flux(plan, generation: 2), "Reconciling");
        Expect("flux-sync", Flux(plan, ready: "False"), "Degraded");
        Expect("flux-sync", """{"kind":"List","items":[]}""", "Missing");
        Expect("cpi", Workloads(["daemonset/vsphere-cpi"], 0), "Degraded");
        Expect("cpi", Workloads(["daemonset/other"], 1), "Missing");
    }

    internal static string Flux(Plan plan, string? applied = null, bool suspended = false, int generation = 1, string ready = "True")
    {
        var metadata = new { name = plan.Name + "-bootstrap", generation };
        var conditions = new[] { new { type = "Ready", status = ready, message = Sensitive } };
        return JsonSerializer.Serialize(new
        {
            kind = "List",
            items = new object[]
            {
                new { kind = "GitRepository", metadata, spec = new { suspend = suspended },
                    status = new { observedGeneration = 1, conditions, artifact = new { revision = "main@sha1:" + Commit } } },
                new { kind = "Kustomization", metadata,
                    status = new { observedGeneration = 1, conditions, lastAppliedRevision = "main@sha1:" + (applied ?? Commit) } }
            }
        });
    }

    internal static string Argo(Plan plan, string sync = "Synced", int minutes = 0) => JsonSerializer.Serialize(new
    {
        kind = "Application",
        metadata = new { name = plan.Name + "-bootstrap" },
        spec = new { syncPolicy = new { automated = new { enabled = true } } },
        status = new
        {
            reconciledAt = DateTime.UtcNow.AddMinutes(minutes),
            health = new { status = "Healthy", message = Sensitive },
            sync = new { status = sync, revision = Commit }
        }
    });

    private static string Workloads(string[] targets, int ready) => JsonSerializer.Serialize(new
    {
        kind = "List",
        items = targets.Select(target => new
        {
            kind = target.StartsWith("daemonset/") ? "DaemonSet" : "Deployment",
            metadata = new { name = target.Split('/')[1], generation = 1 },
            spec = new { replicas = 1 },
            status = new
            {
                readyReplicas = ready,
                updatedReplicas = 1,
                observedGeneration = 1,
                desiredNumberScheduled = 1,
                numberReady = ready,
                updatedNumberScheduled = 1
            }
        })
    });

    private sealed class RejectRequests : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new Exception("Controller setup must not fetch a new release.");
    }

    internal sealed class Fixture(Plan plan) : ITools
    {
        internal bool Unavailable, InvalidPool, DenyAdmission, ExistingRoute, MoreGateways, WrongAddress;
        internal Dictionary<string, JsonNode> Writes = [];

        public Task<Result> Run(string tool, string[] args, CancellationToken ct, Dictionary<string, string>? env = null,
            string? cwd = null, int seconds = 120, string? input = null)
        {
            if (tool != "kubectl" || env == null || !env.ContainsKey("KUBECONFIG")) throw new Exception("Unexpected tool environment.");
            Task<Result> Ok(string output = "") => Task.FromResult(new Result(0, output, ""));
            Task<Result> Fail() => Task.FromResult(new Result(1, Sensitive, Sensitive));
            switch (args[0])
            {
                case "get":
                    if (args[1] == "--raw=/version") return Ok("""{"major":"1","minor":"37"}""");
                    if (args[1] == "--raw=/readyz" || args[1].StartsWith("csidriver/")) return Ok("ok");
                    if (args[1].StartsWith("secret/")) return Ok("kubernetes.io/tls");
                    if (args[1].EndsWith("/talos-ingress/httproutes?limit=1"))
                        return Ok(ExistingRoute ? """{"items":[{}]}""" : """{"items":[]}""");
                    if (args[1].EndsWith("/gateways?limit=100"))
                        return Ok(MoreGateways ? """{"metadata":{"continue":"more"},"items":[]}""" : """{"metadata":{},"items":[]}""");
                    if (args[1].StartsWith("ipaddresspools.")) return Ok(JsonSerializer.Serialize(new
                    {
                        spec = new { addresses = new[] { plan.GatewayVip + "/32" }, autoAssign = InvalidPool }
                    }));
                    if (args[1].StartsWith("storageclass/")) return Ok(Writes["StorageClass"].ToJsonString());
                    if (args[1].StartsWith("gatewayclass.")) return Ok(Gateway());
                    if (args[1].StartsWith("gitrepositories.")) return Unavailable ? Fail() : Ok(Flux(plan));
                    if (args[1].StartsWith("applications.")) return Ok(Argo(plan));
                    if (!args.Contains("--ignore-not-found")) throw new Exception("Unexpected request.");
                    return Ok(Workloads(args.Skip(1).TakeWhile(s => !s.StartsWith('-')).ToArray(), 1));
                case "create":
                    if (args.Contains("--dry-run=server")) return DenyAdmission ? Fail() : Ok();
                    var body = JsonNode.Parse(input!)!;
                    Writes.Add(body["kind"]!.GetValue<string>(), body);
                    return Ok();
                case "wait":
                    return Ok();
                default: throw new Exception("Unexpected mutation.");
            }
        }

        private string Gateway()
        {
            var conditions = new[] { "Accepted", "Programmed", "ResolvedRefs" }.Select(type => new { type, status = "True" });
            var list = new[] { Writes["GatewayClass"].DeepClone(), Writes["Gateway"].DeepClone() };
            list[0]["status"] = JsonSerializer.SerializeToNode(new { conditions });
            list[1]["status"] = JsonSerializer.SerializeToNode(new
            {
                conditions,
                listeners = new[] { new { name = "https", conditions } },
                addresses = new[] { new { value = WrongAddress ? "192.0.2.17" : plan.GatewayVip } }
            });
            return JsonSerializer.Serialize(new { kind = "List", items = list });
        }
    }
}
