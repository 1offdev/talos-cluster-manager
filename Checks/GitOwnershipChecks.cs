using Manager;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

internal static class GitOwnershipChecks
{
    internal static async Task Run(string root)
    {
        var plan = new Plan("test", "192.0.2.8", new());
        var app = AddOn.Get("trivy");
        const string parent = "test-bootstrap", release = "talos-trivy", sensitive = "private-test-value";
        var ns = app.Namespace;
        var target = IntegrationProbe.Targets(app.Id, plan.Name).Single().Split('/')[1];
        var (url, chart) = GitExport.Source(app.Id);
        var hash = new string('a', 40);

        async Task Test(string controller, string issue)
        {
            var flux = controller == "flux";
            var rootNs = flux ? "flux-system" : "argocd";
            var version = issue == "version" ? "0.0.0" : app.Version;
            var state = issue == "stale" ? 1 : 2;
            var observed = new[] { new { type = "Ready", status = "True", message = sensitive } };
            var labels = new Dictionary<string, string>
            {
                ["kustomize.toolkit.fluxcd.io/name"] = parent,
                ["kustomize.toolkit.fluxcd.io/namespace"] = rootNs
            };
            var tracked = new { name = release, @namespace = ns, labels, generation = 2 };
            var annotations = flux
                ? new Dictionary<string, string> { ["meta.helm.sh/release-name"] = release, ["meta.helm.sh/release-namespace"] = ns }
                : new Dictionary<string, string> { ["argocd.argoproj.io/tracking-id"] = $"{release}:apps/Deployment:{ns}/{target}" };
            if (issue == "owner") annotations.Clear();
            var workload = new
            {
                kind = "Deployment", apiVersion = "apps/v1",
                metadata = new { name = target, @namespace = ns, generation = 2, annotations },
                spec = new { replicas = 1 },
                status = new { observedGeneration = 2, updatedReplicas = 1, readyReplicas = issue == "health" ? 0 : 1 }
            };
            var reference = new { kind = "GitRepository", name = parent };
            var source = new
            {
                kind = "GitRepository", metadata = new { name = parent, generation = 2 },
                status = new { observedGeneration = 2, conditions = observed, artifact = new { revision = hash } }
            };
            var bootstrap = new
            {
                kind = "Kustomization", metadata = new { name = parent, @namespace = rootNs, generation = 2 },
                spec = new { sourceRef = reference },
                status = new
                {
                    observedGeneration = state, conditions = observed, lastAppliedRevision = hash,
                    inventory = new { entries = new[] {
                        new { id = $"{ns}_{release}_helm.toolkit.fluxcd.io_HelmRelease" },
                        new { id = issue == "inventory" ? "unknown" : $"{ns}_{release}_source.toolkit.fluxcd.io_HelmRepository" }
                    } }
                }
            };
            var repository = new
            {
                kind = "HelmRepository", apiVersion = "source.toolkit.fluxcd.io/v1", metadata = tracked,
                spec = new { url }, status = new { observedGeneration = 2, conditions = observed }
            };
            var helm = new
            {
                kind = "HelmRelease", apiVersion = "helm.toolkit.fluxcd.io/v2", metadata = tracked,
                spec = new { releaseName = release, targetNamespace = ns, storageNamespace = ns,
                    chart = new { spec = new { chart, version, sourceRef = new { name = release, kind = "HelmRepository" } } } },
                status = new { observedGeneration = 2, conditions = observed, history = new[] {
                    new { name = release, @namespace = ns, chartVersion = app.Version, status = "deployed" } } }
            };
            var destination = new { server = "https://kubernetes.default.svc", @namespace = ns };
            object Status(string revision, string name, string kind, string group, string space) => new
            {
                health = new { status = "Healthy" }, reconciledAt = DateTime.UtcNow.AddHours(state - 2),
                sync = new { status = "Synced", revision },
                resources = new[] { new { name, kind, group, @namespace = space, status = issue == "inventory" ? "OutOfSync" : "Synced" } }
            };
            var argo = new
            {
                kind = "Application", metadata = new { name = parent, @namespace = rootNs }, spec = new { destination },
                status = Status(hash, release, "Application", "argoproj.io", rootNs)
            };
            var child = new
            {
                kind = "Application", apiVersion = "argoproj.io/v1alpha1",
                metadata = new { name = release, @namespace = rootNs, annotations = new Dictionary<string, string> {
                    ["argocd.argoproj.io/tracking-id"] = $"{parent}:argoproj.io/Application:{rootNs}/{release}" } },
                spec = new { destination, source = new { repoURL = url, chart, targetRevision = version, helm = new { releaseName = release } } },
                status = Status(version, target, "Deployment", "apps", ns)
            };
            Task<string> Read(string space, string[] requests)
            {
                object item = requests[0].EndsWith("/" + target) ? workload :
                    requests[0].EndsWith("/" + parent) ? flux ? new { items = new object[] { source, bootstrap } } : argo :
                    flux ? new { items = new object[] { helm, repository } } : child;
                return Task.FromResult(JsonSerializer.Serialize(item));
            }
            if (issue == "ok")
            {
                var raw = AddOn.Get("storage");
                var owner = flux ? JsonSerializer.Serialize(new { items = new object[] { source, bootstrap } })
                    .Replace($"{ns}_{release}_helm.toolkit.fluxcd.io_HelmRelease", "_test-vsphere_storage.k8s.io_StorageClass") :
                    JsonSerializer.Serialize(new { argo.kind, argo.metadata, argo.spec, status = Status(hash, "test-vsphere", "StorageClass", "storage.k8s.io", "") });
                var mark = new Dictionary<string, string> { ["tcm.io/integration-version"] = raw.Version };
                if (!flux) mark["argocd.argoproj.io/tracking-id"] = $"{parent}:storage.k8s.io/StorageClass:/test-vsphere";
                Task<string> Raw(string space, string[] requests) => Task.FromResult(space == "" ? JsonSerializer.Serialize(new
                {
                    kind = "StorageClass", apiVersion = "storage.k8s.io/v1",
                    metadata = new { name = "test-vsphere", labels = flux ? labels : null, annotations = mark },
                    parameters = new { storagepolicyname = "fixture" }, provisioner = "csi.vsphere.vmware.com",
                    reclaimPolicy = "Retain", volumeBindingMode = "WaitForFirstConsumer"
                }) : owner);
                await GitOwnership.Verify(plan, raw, controller, Raw);
                mark.Remove("tcm.io/integration-version");
                try { await GitOwnership.Verify(plan, raw, controller, Raw); throw new Exception("Missing version marker accepted."); }
                catch (SafeError) { }
            }
            try { await GitOwnership.Verify(plan, app, controller, Read); }
            catch (SafeError e) when (issue != "ok" && !e.Message.Contains(sensitive)) { return; }
            if (issue != "ok") throw new Exception($"Unverified {controller} ownership accepted for {issue}.");
        }
        foreach (var controller in new[] { "argo", "flux" })
            foreach (var issue in new[] { "ok", "owner", "version", "inventory", "stale", "health" })
                await Test(controller, issue);

        var options = new DbContextOptionsBuilder<Store>().UseSqlite($"Data Source={root}/owners.db").Options;
        await using var db = new Store(options);
        await db.Database.EnsureCreatedAsync();
        await ManagerBackups.Initialize(db);
        await IntegrationWorker.Initialize(db);
        await Alerts.Initialize(db);
        await Audit.Initialize(db);
        var job = new Job { Name = plan.Name, Vip = plan.Vip, Plan = plan, Status = "Complete" };
        db.Add(job);
        await db.SaveChangesAsync();
        await GitOwnership.Record(db, job, app, "flux", default);
        await GitOwnership.Record(db, job, app, "flux", default);
        if ((await GitOwnership.Owners(db, job.Id)).Single().Value.StartsWith("Flux CD · verified ") == false ||
            await db.AuditEvents.CountAsync() != 2 || await db.AuditEvents.AnyAsync(a => a.Action.StartsWith("Queued")))
            throw new Exception("Incorrect GitOps ownership history or duplicate queue audit.");
        await db.Database.ExecuteSqlAsync($"UPDATE Integrations SET Status='Running' WHERE JobId={job.Id}");
        try { await GitOwnership.Record(db, job, app, "argo", default); throw new Exception("Active install overwritten."); }
        catch (SafeError) { }
        Console.WriteLine("PASS Flux and Argo ownership, inventory, revision, health, persistence and audit checks");
    }
}
