using System.Formats.Tar;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;

namespace Manager;

internal sealed partial class IntegrationInstaller(ITools tools, string dir, AddOn app, CancellationToken ct)
{
    private readonly Dictionary<string, string> environment = new()
    {
        ["KUBECONFIG"] = Path.Combine(dir, "kubeconfig"),
        ["HOME"] = dir,
        ["HELM_CONFIG_HOME"] = dir,
        ["HELM_DATA_HOME"] = dir,
        ["HELM_CACHE_HOME"] = dir
    };

    private async Task<string> Run(string tool, string[] args, string failure, string? input = null, int timeout = 60)
    {
        var result = await tools.Run(tool, args, ct, environment, dir, timeout, input);
        if (result.Code != 0) throw new SafeError(failure);
        return result.Output;
    }

    private Task Create(object resource, string kind) => Run("kubectl", ["create", "-f", "-"],
        $"Could not create {kind}. Check RBAC, admission policy and conflicting resources.", JsonSerializer.Serialize(resource));

    private Task Secret(string name, object data) => Create(new
    {
        apiVersion = "v1",
        kind = "Secret",
        metadata = new { name, @namespace = app.Namespace },
        stringData = data
    }, "service credentials");

    private async Task<string> Download(HttpClient client)
    {
        var path = Path.Combine(dir, app.Id + (app.Url.EndsWith(".yaml", StringComparison.Ordinal) ? ".yaml" : ".tgz"));
        try
        {
            using var response = await client.GetAsync(app.Url, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(16 * 1024 * 1024, ct);
            var bytes = await response.Content.ReadAsByteArrayAsync(ct);
            if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != app.Sha256)
                throw new SafeError("Release digest mismatch. Installation stopped before making changes.");
            await File.WriteAllBytesAsync(path, bytes, ct);
            if (app.Id != "arc") return path;
            await using var archive = new GZipStream(new MemoryStream(bytes), CompressionMode.Decompress);
            await TarFile.ExtractToDirectoryAsync(archive, dir, false, ct);
            return Path.Combine(dir, $"actions-runner-controller-gha-runner-scale-set-{app.Version}", "charts", "gha-runner-scale-set-controller");
        }
        catch (HttpRequestException) { throw new SafeError("Cannot download the pinned GitHub release. Check network access."); }
    }

    internal async Task Install(Job job, IntegrationOptions options, HttpClient client)
    {
        var ns = app.Namespace;
        await Run("kubectl", ["get", "--raw=/readyz"], "The Kubernetes API is unavailable.");
        var version = await Run("kubectl", ["get", "--raw=/version"], "Cannot verify Kubernetes version.");
        using var info = JsonDocument.Parse(version);
        var expected = job.Plan.KubernetesVersion.TrimStart('v').Split('.');
        if (info.RootElement.GetProperty("major").GetString() != expected[0] ||
            info.RootElement.GetProperty("minor").GetString() != expected[1])
            throw new SafeError("Refresh the deployment. Its recorded Kubernetes minor version differs from the server.");
        if (app.Id is "storage" or "listener")
        {
            await ConfigureService(job, options);
            return;
        }
        var canInstall = await Run("kubectl", ["auth", "can-i", "create", "clusterroles.rbac.authorization.k8s.io"],
            "The cluster credentials cannot create cluster roles.");
        if (canInstall.Trim() != "yes") throw new SafeError("Cluster role creation is unavailable.");
        if (app.Id is "flux-sync" or "argo-sync")
        {
            await GitOps.Apply(tools, environment, dir, job, app, options.Git!, ct);
            return;
        }
        if (app.Id != "cpi")
        {
            var existing = await Run("kubectl", ["get", "namespace", ns, "--ignore-not-found", "-o", "name"],
                "Unable to check the target namespace.");
            if (!string.IsNullOrWhiteSpace(existing)) throw new SafeError($"Namespace {ns} exists. Existing installations cannot be adopted.");
        }
        if (app.Id == "csi")
        {
            var ids = await Run("kubectl", ["get", "nodes", "-o", "jsonpath={range .items[*]}{.spec.providerID}{'\\n'}{end}"],
                "Cannot verify node provider IDs.");
            var lines = ids.Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length != job.Nodes.Count(n => !n.Removed) || lines.Any(l => !l.StartsWith("vsphere://", StringComparison.Ordinal)))
                throw new SafeError("Initialize every node with vSphere CPI before installing CSI.");
            await Run("kubectl", ["get", "crd", "volumesnapshots.snapshot.storage.k8s.io", "volumesnapshotclasses.snapshot.storage.k8s.io",
                "volumesnapshotcontents.snapshot.storage.k8s.io"], "Install the Kubernetes volume snapshot CRDs first.");
        }

        var path = await Download(client);
        if (app.Id is not ("cpi" or "flux" or "gateway"))
        {
            var labels = new Dictionary<string, string>();
            if (app.Id is "csi" or "metrics" or "metallb") labels.Add("pod-security.kubernetes.io/enforce", "privileged");
            await Create(new { apiVersion = "v1", kind = "Namespace", metadata = new { name = ns, labels } }, "namespace");
        }
        if (app.Id is "csi" or "flux" or "gateway")
        {
            if (app.Id == "csi")
            {
                var config = $"""
                    [Global]
                    cluster-id = "{job.Name}"
                    [VirtualCenter "{options.Target}"]
                    user = {Quote(options.User)}
                    password = {Quote(options.Password)}
                    port = "443"
                    datacenters = {Quote(options.Scope)}
                    insecure-flag = "false"
                    thumbprint = "{options.Thumbprint}"
                    """;
                await Secret("vsphere-config-secret", new Dictionary<string, string> { ["csi-vsphere.conf"] = config });
            }
            await Run("kubectl", ["create", "-f", path], "Manifest creation failed. Check for existing CRDs and admission errors.", timeout: 180);
            var deployments = app.Id switch
            {
                "gateway" => new[] { "deployment/envoy-gateway" },
                "csi" => ["deployment/vsphere-csi-controller"],
                _ => ["deployment/helm-controller", "deployment/image-automation-controller", "deployment/image-reflector-controller",
                    "deployment/kustomize-controller", "deployment/notification-controller", "deployment/source-controller", "deployment/source-watcher"]
            };
            await Run("kubectl", ["rollout", "status", .. deployments, "-n", ns, "--timeout=300s"],
                "Controller rollout failed. Inspect deployments and events.", timeout: 320);
            if (app.Id == "csi")
                await Run("kubectl", ["rollout", "status", "daemonset/vsphere-csi-node", "-n", ns, "--timeout=120s"],
                    "Check the CSI node daemonset.", timeout: 130);
            return;
        }

        object values = new { };
        if (app.Id == "cpi")
        {
            await Secret("vsphere-cloud-secret", new Dictionary<string, string>
            {
                [options.Target + ".username"] = options.User,
                [options.Target + ".password"] = options.Password
            });
            values = new
            {
                config = new
                {
                    enabled = true,
                    vcenter = options.Target,
                    datacenter = options.Scope,
                    thumbprint = options.Thumbprint,
                    secret = new { create = false }
                }
            };
        }
        if (app.Id == "f5")
        {
            await Secret("f5-bigip-ctlr-login", new { username = options.User, password = options.Password });
            values = new
            {
                @namespace = ns,
                version = "2.20.5",
                rbac = new { namespaced = true },
                ingressClass = new { isDefaultIngressController = false },
                args = new
                {
                    bigip_url = options.Target,
                    bigip_partition = options.Scope,
                    insecure = false,
                    namespaces = new[] { ns },
                    pool_member_type = "nodeport",
                    default_ingress_ip = job.Plan.F5Vip
                }
            };
        }
        await Run("helm", ["install", "talos-" + app.Id, path, "--namespace", ns, "--values", "-", "--wait=watcher",
            "--wait-for-jobs", "--timeout", "7m"], $"Helm installation did not confirm readiness. Inspect talos-{app.Id} in {ns}.",
            JsonSerializer.Serialize(values), 460);
        if (app.Id == "metrics")
            await Run("kubectl", ["wait", "--for=condition=Available", "prometheus.monitoring.coreos.com/talos-metrics-kube-prometh-prometheus",
                "-n", ns, "--timeout=120s"], "Inspect Prometheus operator events and Prometheus availability.", timeout: 130);
        if (app.Id == "metallb")
        {
            var metadata = new { name = "talos-gateway", @namespace = ns };
            await Create(new
            {
                apiVersion = "metallb.io/v1beta1",
                kind = "IPAddressPool",
                metadata,
                spec = new { addresses = new[] { job.Plan.GatewayVip + "/32" }, autoAssign = false }
            }, "MetalLB address pool");
            await Create(new
            {
                apiVersion = "metallb.io/v1beta1",
                kind = "L2Advertisement",
                metadata,
                spec = new { ipAddressPools = new[] { metadata.name } }
            }, "MetalLB advertisement");
        }
    }

    private static string Quote(string input) => "\"" + input.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}
