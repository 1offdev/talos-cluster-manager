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
        await CheckFleet(db, job, monitor);
        commands.Unavailable = false;
        var imported = new Job { Name = "import-test", Vip = "192.0.2.35", Status = "Complete",
            Plan = job.Plan with { Imported = true, Name = "import-test" } };
        db.Add(imported);
        await db.SaveChangesAsync();
        imported.Kubeconfig = vault.Seal("kubeconfig-" + imported.Id, "test");
        await db.SaveChangesAsync();
        var reader = new Fixture(imported.Plan) { NoArgo = true };
        var observations = new ObservationMonitor(factory, reader, vault, scratch, new ClusterMonitor(factory, scratch, reader, vault));
        async Task<GitOpsFleetResult> Observe()
        {
            if (await observations.ScanIntegrations(imported.Id, abort) != null)
                throw new Exception("Discovery changed installation alerts.");
            return await ConsoleService.ReadGitOpsFleet(db, observations, abort);
        }
        var observed = await Observe();
        if (observed.Rows.Any(row => row.JobId == imported.Id) ||
            observed.Observed(imported.Id, "flux") is not { Health.State: "Healthy", Sync.State: "Healthy" } ||
            observed.Observed(imported.Id, "argo") is not { Health.State: "Not detected", NeedsAttention: false, Sync: null })
            throw new Exception("Monitor-only GitOps confused observed status with installation history.");
        var partial = IntegrationProbe.Parse("flux", imported.Plan, Workloads(["deployment/source-controller"], 1), discovery: true);
        if (partial.State != "Partial match" || !partial.NeedsAttention)
            throw new Exception("A partial Flux installation was mistaken for absence or readiness.");
        reader.NoArgo = false;
        reader.Unavailable = true;
        observed = await Observe();
        if (observed.Observed(imported.Id, "flux") is not { Sync.State: "Unavailable", NeedsAttention: true } ||
            observed.Observed(imported.Id, "argo") is not { Health.State: "Healthy", Sync.State: "Healthy" } ||
            reader.Writes.Count != 0 || JsonSerializer.Serialize(observed).Contains(Sensitive))
            throw new Exception("Imported controller observations failed isolation or privacy checks.");
        observations.ForgetInactiveIntegrations([]);
        if (observations.ImportedGitOps(imported.Id).Length != 0) throw new Exception("Retained inactive observations.");
        db.Remove(imported);
        await db.SaveChangesAsync();
        Console.WriteLine("PASS monitor-only controller discovery, absent controller, independent sync failures and no installation records");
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

    private static async Task CheckFleet(Store db, Job job, ObservationMonitor monitor)
    {
        await using var transaction = await db.Database.BeginTransactionAsync();
        Task<GitOpsFleetResult> Fleet() => ConsoleService.ReadGitOpsFleet(db, monitor, default);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO Integrations(JobId,App,Status,Version,Message,Changed,Settings)
            VALUES ({job.Id},'flux','Installed','2',{Sensitive},2,{Sensitive})
            """);
        var fleet = await Fleet();
        if (fleet.Truncated || fleet.Rows is not [
            { Controller: "flux", Installation.Version: "2", Sync.Health.State: "Unavailable" },
            { Controller: "argo", Installation: null, Sync.Health.State: "Healthy" }] ||
            JsonSerializer.Serialize(fleet).Contains(Sensitive))
            throw new Exception("GitOps fleet exposed private data or mismatched records and health.");
        await db.Database.ExecuteSqlAsync($"UPDATE Jobs SET Status='Paused' WHERE Id={job.Id}");
        if ((await Fleet()).Rows.Any(row => row.Sync?.Health != null))
            throw new Exception("Inactive cluster exposed cached sync status.");
        await db.Database.ExecuteSqlAsync($"UPDATE Jobs SET Status='Destroyed' WHERE Id={job.Id}");
        if ((await Fleet()).Rows.Length != 0)
            throw new Exception("Destroyed cluster still appears in GitOps.");
        var jobs = Enumerable.Range(1, 201).Select(i => new Job
        {
            Name = $"cluster-{i}",
            Vip = $"192.0.3.{i}",
            Status = "Complete"
        }).ToArray();
        db.AddRange(jobs);
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO Integrations(JobId,App,Status,Version,Message,Changed)
            SELECT Id,'argo','Installed','1','fixture',Id FROM Jobs WHERE Status='Complete'
            """);
        fleet = await Fleet();
        if (!fleet.Truncated || fleet.Rows.Length != 200 || fleet.Rows[0].JobId != jobs[^1].Id ||
            fleet.Rows[^1].JobId != jobs[1].Id || fleet.Rows.Any(row => row.Sync != null))
            throw new Exception("Fleet failed to bound installation-only entries in descending order.");
        await transaction.RollbackAsync();
        foreach (var fixture in jobs) db.Entry(fixture).State = EntityState.Detached;
        Console.WriteLine("PASS GitOps fleet ordering, limit, cached health, lifecycle and privacy");
    }

    private static async Task Reject(Func<Task> action)
    {
        try { await action(); }
        catch (SafeError) { return; }
        throw new Exception("Unsafe service configuration accepted.");
    }

    private static void CheckControllerParsing(Plan plan)
    {
        void Expect(string app, string body, string state, string? action = null)
        {
            var health = IntegrationProbe.Parse(app, plan, body);
            if (health.State != state || JsonSerializer.Serialize(health).Contains(Sensitive) ||
                action != null && health.Action?.Contains(action, StringComparison.OrdinalIgnoreCase) != true)
                throw new Exception($"Unexpected {app} health. Expected {state}, got {health.State}.");
        }
        var falcon = new List<object>
        {
            new { kind = "Deployment", metadata = new { name = "falcon-operator-controller-manager", generation = 1 },
                spec = new { replicas = 1 }, status = new { observedGeneration = 1, updatedReplicas = 1, readyReplicas = 1 } }
        };
        foreach (var name in Falcon.Resources)
            falcon.Add(new { kind = "CustomResourceDefinition", metadata = new { name = name + ".falcon.crowdstrike.com" },
                status = new { conditions = new[] { new { type = "Established", status = "True", message = Sensitive } } } });
        var response = JsonSerializer.Serialize(new { items = falcon });
        Expect("falcon", response, "Healthy");
        Expect("falcon", response.Replace("True", "False"), "Degraded");
        Expect("falcon", response.Replace("falconnodesensors", "other"), "Missing");
        Expect("falcon", response.Replace("readyReplicas", "unavailableReplicas"), "Degraded");
        Expect("argo-sync", Argo(plan), "Healthy");
        Expect("argo-sync", Argo(plan, sync: "OutOfSync"), "Out of sync", "diff");
        var app = JsonNode.Parse(Argo(plan, sync: "Unknown"))!;
        app["status"]!["conditions"] = JsonSerializer.SerializeToNode(new[]
        {
            new { type = "ComparisonError", message = "app path does not exist " + Sensitive }
        });
        Expect("argo-sync", app.ToJsonString(), "Unknown", "manifest path");
        Expect("argo-sync", Argo(plan, sync: Sensitive), "Unknown");
        Expect("argo-sync", Argo(plan, minutes: -15), "Stale");
        Expect("flux-sync", Flux(plan), "Healthy");
        Expect("flux-sync", Flux(plan, applied: Other), "Out of sync");
        Expect("flux-sync", Flux(plan, applied: Sensitive), "Unknown");
        Expect("flux-sync", Flux(plan, suspended: true), "Suspended", "suspension");
        Expect("flux-sync", Flux(plan, generation: 2), "Reconciling");
        Expect("flux-sync", Flux(plan, ready: "False"), "Degraded", "GitRepository");
        var flux = JsonNode.Parse(Flux(plan, ready: "False"))!;
        flux["items"]![0]!["status"]!["conditions"]![0]!["message"] = "authentication required " + Sensitive;
        Expect("flux-sync", flux.ToJsonString(), "Degraded", "credentials");
        flux["items"]![0]!["status"]!["conditions"]![0]!["status"] = "True";
        flux["items"]![1]!["status"]!["conditions"]![0]!["reason"] = "BuildFailed";
        Expect("flux-sync", flux.ToJsonString(), "Degraded", "referenced files");
        flux["items"]![1]!["status"]!["conditions"]![0]!["message"] = "namespace transformation produces ID conflict: " + Sensitive;
        Expect("flux-sync", flux.ToJsonString(), "Degraded", "Namespace conflict");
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

    internal static string Workloads(string[] targets, int ready) => JsonSerializer.Serialize(new
    {
        kind = "List",
        items = targets.Select(target => new
        {
            kind = target.StartsWith("daemonset/") ? "DaemonSet" : target.StartsWith("statefulset/") ? "StatefulSet" : "Deployment",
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
        internal bool NoArgo, Unavailable, InvalidPool, DenyAdmission, ExistingRoute, MoreGateways, WrongAddress;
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
                    if (NoArgo && args.Contains("argocd")) return Ok("""{"items":[]}""");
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
