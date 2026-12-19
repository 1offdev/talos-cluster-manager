using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Manager;

internal static class PublicationPreflight
{
    internal static async Task Inspect(Store db, Job job, ExportPlan plan, Vault vault, Scratch scratch, ITools tools, CancellationToken ct)
    {
        var app = AddOn.Get(plan.App);
        var previous = await db.Database.SqlQuery<IntegrationState>($"""
            SELECT App,Version,Status,Message,Changed FROM Integrations WHERE JobId={job.Id} AND App={app.Id}
            """).SingleOrDefaultAsync(ct);
        if (previous != null && (previous.Status != "Installed" || previous.Version != app.Version))
            throw new SafeError("Review the pending installation or version difference before publishing.");
        if (plan.PoolOnly && previous == null)
            throw new SafeError("Verify the MetalLB controller before publishing the address pool.");
        if (!plan.PoolOnly && (await GitOwnership.Owners(db, job.Id)).ContainsKey(app.Id))
            throw new SafeError("GitOps ownership was already recorded. Update the existing repository file instead.");
        var dir = Directory.CreateDirectory(Path.Combine(scratch.Root, $"talos-job-publication-{Guid.NewGuid():N}")).FullName;
        try
        {
            var config = Path.Combine(dir, "kubeconfig");
            await File.WriteAllTextAsync(config, vault.Open("kubeconfig-" + job.Id, job.Kubeconfig!), ct);
            string[] scope = app.Namespace == "" ? [] : ["-n", app.Namespace];
            // A Prometheus CR cannot be queried before the monitoring API is installed.
            var targets = IntegrationProbe.Targets(app.Id, job.Name)
                .Where(t => !t.StartsWith("prometheus.", StringComparison.Ordinal)).ToArray();
            if (plan.PoolOnly) targets = ["ipaddresspools.metallb.io/talos-gateway", "l2advertisements.metallb.io/talos-gateway"];
            var result = await tools.Run("kubectl", ["get", .. targets, .. scope, "--ignore-not-found",
                "--request-timeout=10s", "-o", "json"], ct, new() { ["KUBECONFIG"] = config, ["HOME"] = dir }, dir, 15);
            if (result.Code != 0 || result.Output.Length > 8_000_000)
                throw new SafeError("Cannot verify existing workloads. Check permissions and prerequisite CRDs before publishing.");
            if (plan.PoolOnly)
            {
                using var pool = JsonDocument.Parse(string.IsNullOrWhiteSpace(result.Output) ? """{"items":[]}""" : result.Output);
                if (!pool.RootElement.TryGetProperty("items", out var entries) || entries.GetArrayLength() != 0)
                    throw new SafeError("A MetalLB pool or advertisement already exists. Compare its addresses and ownership manually before adoption.");
            }
            else Validate(app, plan.Controller, previous != null, targets.Length, result.Output);
        }
        finally { Directory.Delete(dir, true); }
    }

    internal static void Validate(AddOn app, string controller, bool installed, int count, string response)
    {
        using var json = JsonDocument.Parse(string.IsNullOrWhiteSpace(response) ? """{"items":[]}""" : response);
        var root = json.RootElement;
        JsonElement[] items = root.TryGetProperty("items", out var list) ? list.EnumerateArray().ToArray() : [root];
        if (items.Length != (installed ? count : 0))
            throw new SafeError("Live resources differ from installation history. Resolve unexpected or missing workloads before publishing.");
        if (installed && !GitExport.Raw(app) && controller == "argo")
            throw new SafeError("Argo CD renders charts without adopting Helm release state. Plan a manual Helm handoff or use Flux.");
        foreach (var item in items)
        {
            var metadata = item.GetProperty("metadata");
            string? Read(string section, string key) => metadata.TryGetProperty(section, out var values) &&
                values.TryGetProperty(key, out var field) ? field.GetString() : null;
            if (metadata.TryGetProperty("deletionTimestamp", out _) ||
                Read("annotations", "argocd.argoproj.io/tracking-id") != null ||
                Read("labels", "argocd.argoproj.io/instance") != null ||
                Read("labels", "kustomize.toolkit.fluxcd.io/name") != null ||
                Read("labels", "helm.toolkit.fluxcd.io/name") != null ||
                Read("annotations", "meta.helm.sh/release-name") != (GitExport.Raw(app) ? null : GitExport.Release(app)) ||
                Read("annotations", "meta.helm.sh/release-namespace") != (GitExport.Raw(app) ? null : app.Namespace))
                throw new SafeError("Workload ownership conflicts with this handoff. Check GitOps tracking and Helm release metadata.");
        }
    }
}
