using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace Manager;

public record IntegrationHealth(DateTime Checked, string State, string Detail)
{
    public string? Action { get; init; }
    public bool Stale => DateTime.UtcNow - Checked > TimeSpan.FromMinutes(2);
    public bool NeedsAttention => State is not ("Healthy" or "Suspended");
}

public sealed partial class ObservationMonitor
{
    private readonly ConcurrentDictionary<int, Dictionary<string, IntegrationHealth>> integrationResults = new();

    private readonly ConcurrentDictionary<int, GitOpsObservation[]> importedGitOps = new();

    internal GitOpsObservation[] ImportedGitOps(int id) => importedGitOps.GetValueOrDefault(id) ?? [];

    internal IntegrationHealth? LatestIntegration(int id, IntegrationState entry)
    {
        if (entry.Status is not ("Installed" or "Paused") || !integrationResults.TryGetValue(id, out var samples) ||
            !samples.TryGetValue(entry.App, out var sample) || sample.Checked < DateTimeOffset.FromUnixTimeSeconds(entry.Changed).UtcDateTime)
            return null;
        return sample;
    }

    internal void ForgetInactiveIntegrations(int[] ids)
    {
        if (integrationResults.IsEmpty && importedGitOps.IsEmpty) return;
        var active = ids.ToHashSet();
        foreach (var id in importedGitOps.Keys)
            if (!active.Contains(id)) importedGitOps.TryRemove(id, out _);
        foreach (var id in integrationResults.Keys)
            if (!active.Contains(id)) integrationResults.TryRemove(id, out _);
    }

    // Imports have no local installer history. Probe only known names without claiming ownership.
    private async Task<GitOpsObservation[]> ObserveGitOps(Job job, CancellationToken ct)
    {
        var dir = DirectoryForProbe();
        try
        {
            var kube = await WriteConfig(job, dir, "kubeconfig", job.Kubeconfig, ct);
            async Task<IntegrationHealth> Read(string app)
            {
                if (!kube) return new(DateTime.UtcNow, "Unavailable", "Check the imported kubeconfig.");
                return await TryRead(() => IntegrationProbe.Read(tools, dir, job.Plan, AddOn.Get(app), ct, discovery: true), ct)
                    ?? new(DateTime.UtcNow, "Unavailable", "Check Kubernetes access, resource types and read permissions.");
            }

            async Task<GitOpsObservation> Inspect(string controller)
            {
                var health = await Read(controller);
                var sync = health.State is "Not detected" or "Unavailable" ? null : await Read(controller + "-sync");
                return new(controller, health, sync);
            }

            return await Task.WhenAll(Inspect("flux"), Inspect("argo"));
        }
        finally { Directory.Delete(dir, true); }
    }

    internal async Task<bool?> ScanIntegrations(int id, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var job = await Load(db, id, ct);
        if (job.Plan.Imported)
        {
            importedGitOps[id] = await ObserveGitOps(job, ct);
            return null;
        }
        var entries = await db.Database.SqlQuery<IntegrationState>($"""
            SELECT App,Version,Status,Message,Changed FROM Integrations WHERE JobId={id} AND Status IN ('Installed','Paused')
            """).ToArrayAsync(ct);
        if (entries.Length == 0)
        {
            integrationResults.TryRemove(id, out _);
            return false;
        }
        var dir = DirectoryForProbe();
        try
        {
            bool kube = await WriteConfig(job, dir, "kubeconfig", job.Kubeconfig, ct);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(25));
            var results = new ConcurrentDictionary<string, IntegrationHealth>();
            await Parallel.ForEachAsync(entries, new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = ct },
                async (entry, token) =>
                {
                    IntegrationHealth? sample = null;
                    if (kube && !limit.IsCancellationRequested)
                        sample = await TryRead(() => IntegrationProbe.Read(tools, dir, job.Plan, AddOn.Get(entry.App), limit.Token), token);
                    results[entry.App] = sample ?? new(DateTime.UtcNow, "Unavailable", "Check API access, resource types and read permissions.");
                });
            integrationResults[id] = new(results);
            return entries.Any(e => e.Status == "Installed" && results[e.App].NeedsAttention);
        }
        finally { Directory.Delete(dir, true); }
    }
}

// Read only the named objects deployed by the pinned releases. Controller messages,
// annotations, repository URLs and raw manifest contents never leave this parser.
internal static class IntegrationProbe
{
    internal static string[] Targets(string app, string cluster) => app switch
    {
        "storage" => [$"storageclass/{cluster}-vsphere"],
        "listener" => [$"gatewayclass.gateway.networking.k8s.io/{cluster}-envoy", $"gateway.gateway.networking.k8s.io/{cluster}-envoy"],
        "cpi" => ["daemonset/vsphere-cpi"],
        "csi" => ["deployment/vsphere-csi-controller", "daemonset/vsphere-csi-node"],
        "kyverno" => ["deployment/kyverno-admission-controller", "deployment/kyverno-background-controller",
            "deployment/kyverno-cleanup-controller", "deployment/kyverno-reports-controller"],
        "cert-manager" => ["deployment/cert-manager", "deployment/cert-manager-cainjector", "deployment/cert-manager-webhook"],
        "trivy" => ["deployment/talos-trivy-trivy-operator"],
        "external-secrets" => ["deployment/talos-external-secrets", "deployment/talos-external-secrets-webhook",
            "deployment/talos-external-secrets-cert-controller"],
        "falco" => ["daemonset/talos-falco"],
        "kube-bench" => ["job/kube-bench"],
        "kubearmor" => ["daemonset/kubearmor", "deployment/kubearmor-controller"],
        "sigstore" => ["deployment/talos-sigstore-policy-controller-webhook"],
        "spire" => ["statefulset/talos-spire-server", "daemonset/talos-spire-agent", "daemonset/talos-spire-spiffe-csi-driver"],
        "velero" => ["deployment/velero"],
        "falcon" => [Falcon.Controller, .. Falcon.Definitions],
        "gateway" => ["deployment/envoy-gateway"],
        "metallb" => ["daemonset/talos-metallb-frr-k8s", "daemonset/talos-metallb-speaker",
            "deployment/talos-metallb-frr-k8s-statuscleaner", "deployment/talos-metallb-controller"],
        "f5" => ["deployment/talos-f5-f5-bigip-ctlr"],
        "arc" => ["deployment/talos-arc-gha-rs-controller"],
        "arc-runners" => [RunnerSetup.Target(cluster)],
        "metrics" => ["deployment/talos-metrics-grafana", "deployment/talos-metrics-kube-state-metrics",
            "deployment/talos-metrics-kube-prometh-operator", "daemonset/talos-metrics-prometheus-node-exporter",
            "prometheus.monitoring.coreos.com/talos-metrics-kube-prometh-prometheus"],
        "argo" => ["deployment/talos-argo-argocd-applicationset-controller", "deployment/talos-argo-argocd-notifications-controller",
            "deployment/talos-argo-argocd-repo-server", "deployment/talos-argo-argocd-server", "deployment/talos-argo-argocd-dex-server",
            "deployment/talos-argo-argocd-redis", "statefulset/talos-argo-argocd-application-controller"],
        "flux" => ["deployment/helm-controller", "deployment/image-automation-controller", "deployment/image-reflector-controller",
            "deployment/kustomize-controller", "deployment/notification-controller", "deployment/source-controller", "deployment/source-watcher"],
        "flux-sync" => [$"gitrepositories.source.toolkit.fluxcd.io/{cluster}-bootstrap", $"kustomizations.kustomize.toolkit.fluxcd.io/{cluster}-bootstrap"],
        "argo-sync" => [$"applications.argoproj.io/{cluster}-bootstrap"],
        _ => throw new SafeError("Unsupported integration health check.")
    };

    internal static async Task<IntegrationHealth> Read(ITools tools, string dir, Plan plan, AddOn app, CancellationToken ct,
        IntegrationOptions? reviewed = null, bool discovery = false)
    {
        var targets = Targets(app.Id, plan.Name);
        string[] scope = app.Namespace.Length == 0 ? [] : ["-n", app.Namespace];
        var result = await tools.Run("kubectl", ["get", ..targets, ..scope, "--ignore-not-found",
            "--request-timeout=5s", "-o", "json"], ct, new() { ["KUBECONFIG"] = Path.Combine(dir, "kubeconfig"), ["HOME"] = dir }, dir, 8);
        if (result.Code != 0 || result.Output.Length > 8_000_000) throw new SafeError("Integration query failed.");
        return Parse(app.Id, plan, result.Output, reviewed, discovery);
    }

    internal static IntegrationHealth Parse(string app, Plan plan, string json, IntegrationOptions? reviewed = null, bool discovery = false)
    {
        var now = DateTime.UtcNow;
        IntegrationHealth empty = discovery
            ? new(now, "Not detected", app.EndsWith("-sync") ? "No TCM bootstrap resources found." : "No matching workloads in the default namespace.")
            : new(now, "Missing", "Expected resources were not found.");
        if (string.IsNullOrWhiteSpace(json)) return empty;
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        JsonElement[] items = root.TryGetProperty("items", out var list) ? list.EnumerateArray().ToArray() : [root];
        if (items.Length == 0) return empty;
        var targets = Targets(app, plan.Name);
        var ordered = new List<JsonElement>();
        foreach (var target in targets)
        {
            var parts = target.Split('/');
            var name = parts[1];
            var kind = parts[0].Split('.')[0] switch
            {
                "gitrepositories" => "GitRepository",
                "kustomizations" => "Kustomization",
                "applications" => "Application",
                "autoscalingrunnersets" => "AutoscalingRunnerSet",
                var value => value
            };
            var resource = items.SingleOrDefault(i => Text(i, "metadata", "name") == name &&
                string.Equals(Text(i, "kind"), kind, StringComparison.OrdinalIgnoreCase));
            if (resource.ValueKind == JsonValueKind.Undefined) return new(now, discovery ? "Partial match" : "Missing", $"Check {target}.");
            if (Text(resource, "metadata", "deletionTimestamp") != null) return new(now, "Removing", $"Inspect {target}.");
            ordered.Add(resource);
        }
        if (app == "storage") return ExpectedStorage(ordered[0], null)
            ? new(now, "Healthy", "Retained, delayed-binding vSphere class present. Provisioning has not been tested.")
            : new(now, "Degraded", "Review the provisioner, storage policy, default status and retention settings.");
        if (app == "listener") return Gateway(now, plan, ordered[0], ordered[1], reviewed);
        if (app == "flux-sync") return Flux(now, ordered[0], ordered[1]);
        if (app == "argo-sync") return Argo(now, ordered[0]);
        if (app == "arc-runners")
        {
            var scaleSet = ordered[0];
            if (Current(scaleSet) && Text(scaleSet, "status", "phase") == "Running")
                return new(now, "Healthy", $"ARC reports Running. Use {RunnerSetup.Name(plan.Name)} in runs-on and verify a trusted workflow.");
            return new(now, "Degraded", "Scale set pending or outdated. Check the ARC listener, GitHub access and controller version.");
        }
        if (app == "kube-bench")
        {
            var conditions = Field(ordered[0], "status", "conditions");
            if (conditions.ValueKind == JsonValueKind.Array && conditions.EnumerateArray().Any(c =>
                Text(c, "type") == "Complete" && Text(c, "status") == "True"))
                return new(now, "Healthy", "One assessment Job completed. Review its logs for findings. Compliance is unverified.");
            return new(now, "Degraded", "Assessment incomplete. Check Job events and pod logs.");
        }
        var unready = ordered.FindIndex(r => !Ready(r));
        if (unready >= 0) return new(now, "Degraded", $"Check readiness and rollout of {targets[unready]}.");
        if (app == "velero") return new(now, "Healthy", "Controller ready. Check backup locations, recent backups and restore tests separately.");
        if (app == "falcon") return new(now, "Healthy", "Operator ready and five definitions established. Sensor coverage is unverified.");
        return new(now, "Healthy", $"{ordered.Count} of {targets.Length} monitored resources ready.");
    }

    private static JsonElement Field(JsonElement item, params string[] path)
    {
        foreach (var key in path)
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty(key, out item)) return default;
        return item;
    }

    private static string? Text(JsonElement item, params string[] path) =>
        Field(item, path) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private static int Number(JsonElement item, string group, string key) =>
        Field(item, group, key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var n) ? n : -1;

    private static bool Current(JsonElement item) =>
        Number(item, "metadata", "generation") > 0 && Number(item, "status", "observedGeneration") >= Number(item, "metadata", "generation");

    private static string Condition(JsonElement item, string type) =>
        Condition(Field(item, "status", "conditions"), type, Number(item, "metadata", "generation"));

    private static string Condition(JsonElement conditions, string type, int generation)
    {
        if (conditions.ValueKind == JsonValueKind.Array)
            foreach (var condition in conditions.EnumerateArray())
                if (Text(condition, "type") == type)
                {
                    var observed = Field(condition, "observedGeneration");
                    if (observed.ValueKind == JsonValueKind.Number && observed.GetInt32() < generation)
                        return "unknown";
                    return Text(condition, "status") switch { "True" => "ready", "False" => "failed", _ => "unknown" };
                }
        return "unknown";
    }

    internal static bool ExpectedStorage(JsonElement item, string? policy)
    {
        var selected = Text(item, "parameters", "storagepolicyname");
        return !string.IsNullOrWhiteSpace(selected) && (policy == null || selected == policy) &&
            Text(item, "provisioner") == "csi.vsphere.vmware.com" &&
            Text(item, "reclaimPolicy") == "Retain" && Text(item, "volumeBindingMode") == "WaitForFirstConsumer" &&
            Text(item, "metadata", "annotations", "storageclass.kubernetes.io/is-default-class") != "true" &&
            Text(item, "metadata", "annotations", "storageclass.beta.kubernetes.io/is-default-class") != "true";
    }

    private static IntegrationHealth Gateway(DateTime now, Plan plan, JsonElement gatewayClass, JsonElement gateway, IntegrationOptions? reviewed)
    {
        if (Text(gatewayClass, "spec", "controllerName") != "gateway.envoyproxy.io/gatewayclass-controller" ||
            Text(gateway, "spec", "gatewayClassName") != plan.Name + "-envoy" ||
            Condition(gatewayClass, "Accepted") != "ready" || Condition(gateway, "Accepted") != "ready" ||
            Condition(gateway, "Programmed") != "ready")
            return new(now, "Degraded", "Check the GatewayClass, Gateway admission and programming status.");
        var addresses = Field(gateway, "status", "addresses");
        if (plan.GatewayVip == null || addresses.ValueKind != JsonValueKind.Array || addresses.GetArrayLength() != 1 ||
            Text(addresses[0], "value") != plan.GatewayVip)
            return new(now, "Degraded", "Gateway address differs from the single reserved VIP. Check MetalLB.");
        var listeners = Field(gateway, "status", "listeners");
        var spec = Field(gateway, "spec", "listeners");
        if (spec.ValueKind != JsonValueKind.Array || spec.GetArrayLength() != 1 || Text(spec[0], "protocol") != "HTTPS" ||
            Field(spec[0], "port") is not { ValueKind: JsonValueKind.Number } port || port.GetInt32() != 443 || Text(spec[0], "tls", "mode") != "Terminate" ||
            Text(spec[0], "allowedRoutes", "namespaces", "from") != "Same" ||
            Field(spec[0], "tls", "certificateRefs") is not { ValueKind: JsonValueKind.Array } certificates ||
            certificates.GetArrayLength() != 1 || string.IsNullOrWhiteSpace(Text(certificates[0], "name")) ||
            string.IsNullOrWhiteSpace(Text(spec[0], "hostname")) ||
            listeners.ValueKind != JsonValueKind.Array || listeners.GetArrayLength() != 1 ||
            Text(listeners[0], "name") != "https")
            return new(now, "Degraded", "Verify HTTPS listener configuration.");
        if (reviewed != null && (Text(spec[0], "hostname") != reviewed.Target || Text(certificates[0], "name") != reviewed.Scope))
            return new(now, "Degraded", "The stored hostname or certificate reference differs from the reviewed settings.");
        var conditions = Field(listeners[0], "conditions");
        var generation = Number(gateway, "metadata", "generation");
        if (Condition(conditions, "Accepted", generation) != "ready" || Condition(conditions, "ResolvedRefs", generation) != "ready" ||
            Condition(conditions, "Programmed", generation) != "ready")
            return new(now, "Degraded", "Verify the HTTPS listener and TLS Secret reference.");
        return new(now, "Healthy", "Gateway reports HTTPS programmed on the reserved VIP. Traffic and certificates have not been tested.");
    }

    private static bool Ready(JsonElement item)
    {
        var kind = Text(item, "kind");
        if (kind == "CustomResourceDefinition")
        {
            var conditions = Field(item, "status", "conditions");
            return conditions.ValueKind == JsonValueKind.Array && conditions.EnumerateArray().Any(c =>
                Text(c, "type") == "Established" && Text(c, "status") == "True");
        }
        if (kind == "Prometheus") return Condition(item, "Available") == "ready";
        if (!Current(item)) return false;
        bool daemon = kind == "DaemonSet";
        int desired = daemon ? Number(item, "status", "desiredNumberScheduled") : Number(item, "spec", "replicas");
        return desired > 0 && Number(item, "status", daemon ? "numberReady" : "readyReplicas") >= desired &&
            Number(item, "status", daemon ? "updatedNumberScheduled" : "updatedReplicas") >= desired;
    }

    private static string? Revision(string? value)
    {
        if (value == null || value.Length > 300) return null;
        var hash = value.Split(':').Last();
        return Regex.IsMatch(hash, @"\A(?:[a-fA-F0-9]{40}|[a-fA-F0-9]{64})\z") ? hash : null;
    }

    private static string Short(string? revision) => revision?[..12] ?? "unknown";

    // Only emit fixed advice. Controller messages can contain private repository URLs and credentials.
    private static string Advice(JsonElement issue, string fallback)
    {
        var message = Text(issue, "message") ?? "";
        bool Mentions(string fragment) => message.Contains(fragment, StringComparison.OrdinalIgnoreCase);
        if (Text(issue, "reason") == "AuthenticationFailed" || Mentions("authentication failed") ||
            Mentions("authentication required") || Mentions("unauthorized") || Mentions("permission denied (publickey)"))
            return "Verify repository credentials and read access to the selected revision.";
        if (Mentions("namespace transformation produces ID conflict"))
            return "Namespace conflict. Check whether the target namespace or a Kustomize namespace override gives multiple resources the same identity.";
        if (Mentions("path not found") || Mentions("path does not exist") || Mentions("no such file or directory"))
            return "Check the manifest path and file names at the selected Git revision.";
        return Text(issue, "reason") switch
        {
            "BuildFailed" => "Validate the Kustomization and its referenced files at the selected revision.",
            "HealthCheckFailed" => "Inspect the workload rollout and failing health checks.",
            "GitOperationFailed" => "Check repository reachability, read access and the selected branch.",
            _ => fallback
        };
    }

    private static string FluxFailure(JsonElement resource, string fallback)
    {
        var conditions = Field(resource, "status", "conditions");
        // Called only after Condition has verified that Ready is false for this generation.
        return Advice(conditions.EnumerateArray().First(c => Text(c, "type") == "Ready"), fallback);
    }

    private static IntegrationHealth Flux(DateTime now, JsonElement source, JsonElement sync)
    {
        var available = Revision(Text(source, "status", "artifact", "revision"));
        var applied = Revision(Text(sync, "status", "lastAppliedRevision"));
        var fetched = Condition(source, "Ready");
        var reconciled = Condition(sync, "Ready");
        var suspended = Field(source, "spec", "suspend").ValueKind == JsonValueKind.True ||
            Field(sync, "spec", "suspend").ValueKind == JsonValueKind.True;
        var state = suspended ? "Suspended" :
            fetched == "failed" || reconciled == "failed" ? "Degraded" :
            !Current(source) || !Current(sync) ? "Reconciling" :
            fetched != "ready" || reconciled != "ready" || available == null || applied == null ? "Unknown" :
            available != applied ? "Out of sync" : "Healthy";
        return new(now, state, $"Source {fetched} · {Short(available)} · Kustomization {reconciled} · applied {Short(applied)}")
        {
            Action = state switch
            {
                "Healthy" => null,
                "Suspended" => "Review the GitRepository and Kustomization suspension flags before resuming reconciliation.",
                "Out of sync" => "Compare source and applied commits, then check pending Kustomization reconciliation.",
                "Reconciling" => "Wait for Flux to observe the latest resource generation.",
                "Degraded" when fetched == "failed" => FluxFailure(source, "Inspect GitRepository readiness and source access."),
                "Degraded" => FluxFailure(sync, "Inspect Kustomization readiness and apply permissions."),
                _ => "Check Flux controller readiness and the reported Git revisions."
            }
        };
    }

    private static string? ArgoAdvice(JsonElement app, string state, bool enabled)
    {
        if (state == "Healthy") return null;
        if (state == "Stale") return "Check the application controller and refresh the Application comparison.";
        var conditions = Field(app, "status", "conditions");
        if (conditions.ValueKind == JsonValueKind.Array)
            foreach (var condition in conditions.EnumerateArray())
                if (Text(condition, "type") is "ComparisonError" or "InvalidSpecError" or "SyncError")
                    return Advice(condition, "Verify the Application source, manifest path and project permissions.");
        var operation = Field(app, "status", "operationState");
        if (Text(operation, "phase") is "Failed" or "Error")
            return Advice(operation, "Review the failed sync operation and destination permissions.");
        return state switch
        {
            "Out of sync" when enabled => "Review the resource diff and check for blocked automatic sync.",
            "Out of sync" => "Review the resource diff before a manual sync. Automatic sync is off.",
            "Suspended" => "Inspect suspended resources before resuming their rollout.",
            "Unknown" => "Check Application comparison status and the selected revision.",
            _ => "Inspect workload health and rollout events in the destination namespace."
        };
    }

    private static IntegrationHealth Argo(DateTime now, JsonElement app)
    {
        var compared = Revision(Text(app, "status", "sync", "revision"));
        var sync = Text(app, "status", "sync", "status") switch
        {
            "Synced" => "Synced",
            "OutOfSync" => "Out of sync",
            _ => "Unknown"
        };
        var health = Text(app, "status", "health", "status") switch
        {
            "Healthy" => "Healthy",
            "Degraded" => "Degraded",
            "Missing" => "Missing",
            "Suspended" => "Suspended",
            "Progressing" => "Progressing",
            _ => "Unknown"
        };
        var automatic = Field(app, "spec", "syncPolicy", "automated");
        var enabled = automatic.ValueKind == JsonValueKind.Object && Field(automatic, "enabled").ValueKind != JsonValueKind.False;
        var timestamp = Field(app, "status", "reconciledAt");
        DateTime? at = timestamp.ValueKind == JsonValueKind.String && timestamp.TryGetDateTimeOffset(out var time) ? time.UtcDateTime : null;
        var state = at == null || at < now.AddMinutes(-10) || at > now.AddMinutes(1) ? "Stale" :
            sync != "Synced" ? sync : health != "Healthy" ? health : compared == null ? "Unknown" : "Healthy";
        return new(now, state, $"{sync} · {health} · compared {Short(compared)} · auto-sync {(enabled ? "on" : "off")} · reconciled {at?.ToString("yyyy-MM-dd HH:mm:ss 'UTC'") ?? "unknown"}")
        {
            Action = ArgoAdvice(app, state, enabled)
        };
    }
}
