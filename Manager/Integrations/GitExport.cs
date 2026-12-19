using System.Text;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using YamlDotNet.RepresentationModel;
using YamlDotNet.Serialization;

namespace Manager;

internal record ExportPlan(string App, string Controller, string Directory, string Target = "", string Scope = "", string Thumbprint = "", int Min = 0, int Max = 2, bool PoolOnly = false)
{
    public override string ToString() => "Integration export";
}

internal record GitFile(string Path, string Body)
{
    internal string Digest => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Body)));
    public override string ToString() => Path;
}

// Only reviewed catalog documents and typed public settings enter Git. Never export cluster YAML,
// Helm release state, kubeconfigs or the install queue's encrypted settings.
internal static class GitExport
{
    internal static bool Supports(string id) => id is not ("flux" or "argo" or "flux-sync" or "argo-sync");
    internal static bool Raw(AddOn app) => app.Url.EndsWith(".yaml", StringComparison.Ordinal) || app.Id is "storage" or "listener";
    internal static string Release(AddOn app) => "talos-" + app.Id;

    internal static void Validate(Job job, ExportPlan plan)
    {
        var app = AddOn.Get(plan.App);
        if (!Supports(app.Id) || plan.Controller is not ("flux" or "argo") ||
            plan.Directory.Length is < 1 or > 190 || plan.Directory.Split('/').Any(part =>
                !Regex.IsMatch(part, @"\A[a-zA-Z0-9_-][a-zA-Z0-9_.-]*\z") || part.Contains("..")))
            throw new SafeError("Choose an integration, controller and relative directory such as clusters/development.");
        if (job.Status != "Complete" || job.Plan.Imported || job.Kubeconfig == null)
            throw new SafeError("Choose a completed managed cluster.");
        var options = new IntegrationOptions(Target: plan.Target, Scope: plan.Scope, Thumbprint: plan.Thumbprint);
        options.ValidateService(app.Id, job.Plan);
        if (app.Id == "arc-runners") RunnerSetup.Validate(new(plan.Target, plan.Scope, plan.Min, plan.Max));
        if (app.Id == "cpi" && (Uri.CheckHostName(plan.Target) is not (UriHostNameType.Dns or UriHostNameType.IPv4) ||
            !Regex.IsMatch(plan.Thumbprint, @"\A([A-Fa-f0-9]{2}:){19}[A-Fa-f0-9]{2}\z") ||
            !Regex.IsMatch(plan.Scope, @"\A[A-Za-z0-9][A-Za-z0-9_. -]{0,100}\z")))
            throw new SafeError("Check the vCenter hostname, datacenter and colon-separated SHA-1 certificate thumbprint.");
        if (app.Id == "f5" && (job.Plan.F5Vip == null || !Uri.TryCreate(plan.Target, UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || uri.IsLoopback || uri.UserInfo != "" || uri.GetLeftPart(UriPartial.Authority) != plan.Target ||
            !Regex.IsMatch(plan.Scope, @"\A[A-Za-z][A-Za-z0-9_-]{0,63}\z") || plan.Scope.Equals("Common", StringComparison.OrdinalIgnoreCase)))
            throw new SafeError("Enter a dedicated partition and HTTPS BIG-IP origin. Check the F5 VIP reservation.");
        if (plan.PoolOnly && app.Id != "metallb") throw new SafeError("Choose MetalLB for an address pool.");
        if (plan.PoolOnly && job.Plan.GatewayVip == null) throw new SafeError("Reserve a gateway VIP first.");
    }

    internal static async Task<GitFile> Build(Job job, ExportPlan plan, Func<string, CancellationToken, Task<byte[]>> fetch, CancellationToken ct)
    {
        Validate(job, plan);
        var app = AddOn.Get(plan.App);
        var docs = new List<string>();
        var writer = new SerializerBuilder().DisableAliases().WithQuotingNecessaryStrings()
            .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull).Build();
        void Add(object item) => docs.Add(writer.Serialize(item));
        var ns = app.Namespace;
        if (plan.PoolOnly)
        {
            var metadata = new { name = "talos-gateway", @namespace = ns };
            Add(new { apiVersion = "metallb.io/v1beta1", kind = "IPAddressPool", metadata,
                spec = new { addresses = new[] { job.Plan.GatewayVip + "/32" }, autoAssign = false } });
            Add(new { apiVersion = "metallb.io/v1beta1", kind = "L2Advertisement", metadata,
                spec = new { ipAddressPools = new[] { metadata.name } } });
        }
        else if (app.Id == "storage")
            Add(IntegrationInstaller.StorageManifest(job.Name + "-vsphere", plan.Scope));
        else if (app.Id == "listener")
        {
            var gateway = IntegrationInstaller.GatewayManifests(job.Plan, new(Target: plan.Target, Scope: plan.Scope));
            Add(gateway.Class);
            Add(gateway.Listener);
        }
        else
        {
            if (!Raw(app) && app.Id != "cpi" || app.Id is "csi" or "kube-bench")
            {
                var labels = new Dictionary<string, string>();
                if (app.Id is "csi" or "metrics" or "metallb" or "kube-bench" || SecurityApps.Privileged(app.Id))
                    labels.Add("pod-security.kubernetes.io/enforce", "privileged");
                Add(new { apiVersion = "v1", kind = "Namespace", metadata = new { name = ns, labels } });
            }
            if (Raw(app))
            {
                var bytes = await fetch("integration-" + app.Id, ct);
                if (Convert.ToHexStringLower(SHA256.HashData(bytes)) != app.Sha256)
                    throw new SafeError("Manifest digest mismatch.");
                var body = Encoding.UTF8.GetString(bytes);
                if (app.Id == "kube-bench")
                    body = Regex.Replace(body, @"(?m)^metadata:\s*$", "metadata:\n  namespace: " + ns);
                docs.Add(body);
            }
            else
            {
                foreach (var resource in Chart(app, job, plan)) Add(resource);
            }
        }
        var header = $"# {app.Label} {app.Version} · {plan.Controller} · review cluster-specific values before reuse\n";
        var content = string.Join("\n---\n", docs);
        if (Raw(app)) content = Stamp(content, app, job.Name);
        var filename = plan.PoolOnly ? "metallb-pool" : app.Id;
        return new($"{plan.Directory}/{filename}.yaml", header + content);
    }

    // Insert only the version evidence. Re-serializing upstream CRDs can change YAML scalar types.
    internal static string Stamp(string body, AddOn app, string cluster)
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(body));
        var targets = IntegrationProbe.Targets(app.Id, cluster)
            .Select(path => path.Split('/')).Select(parts => parts[0].Split('.')[0] + "/" + parts[1]).ToHashSet();
        var edits = new List<(int Index, string Text)>();
        foreach (var doc in yaml.Documents)
        {
            if (doc.RootNode is YamlScalarNode { Value: "" or null }) continue;
            if (doc.RootNode is not YamlMappingNode map || !map.Children.TryGetValue("kind", out var kind) ||
                kind.ToString() is "Secret" or "List" || map.Children.ContainsKey("stringData"))
                throw new SafeError("The release contains a Secret or unrecognized document. Review it independently.");
            var metadata = (YamlMappingNode)map["metadata"];
            if (!targets.Remove(kind.ToString().ToLowerInvariant() + "/" + metadata["name"])) continue;
            var hasAnnotations = metadata.Children.TryGetValue("annotations", out var annotations);
            var parent = hasAnnotations ? (YamlMappingNode)annotations! : metadata;
            if (parent.Style == YamlDotNet.Core.Events.MappingStyle.Flow || parent.Children.Count == 0)
                throw new SafeError("Unexpected manifest metadata. Review the release before exporting.");
            var start = parent.Children.Keys.First().Start;
            var indent = new string(' ', (int)start.Column - 1);
            var entry = $"tcm.io/integration-version: \"{app.Version}\"";
            edits.Add(((int)start.Index, (hasAnnotations ? entry : "annotations:\n" + indent + "  " + entry) + "\n" + indent));
        }
        if (targets.Count != 0) throw new SafeError("The release no longer matches the expected workload names.");
        var output = new StringBuilder(body);
        foreach (var edit in edits.OrderByDescending(e => e.Index)) output.Insert(edit.Index, edit.Text);
        return output.ToString();
    }

    internal static (string Repo, string Chart) Source(string id) => id switch
    {
        "metallb" => ("https://metallb.github.io/metallb", "metallb"),
        "metrics" => ("https://prometheus-community.github.io/helm-charts", "kube-prometheus-stack"),
        "f5" => ("https://f5networks.github.io/charts/stable", "f5-bigip-ctlr"),
        "cpi" => ("https://github.com/kubernetes/cloud-provider-vsphere.git", "charts/vsphere-cpi"),
        "arc-runners" => ("https://github.com/actions/actions-runner-controller.git", "charts/" + RunnerSetup.Chart),
        "arc" => ("https://github.com/actions/actions-runner-controller.git", "charts/gha-runner-scale-set-controller"),
        _ => SecurityApps.ChartSource(id)
    };

    internal static string Revision(AddOn app) => app.Id switch
    {
        "cpi" or "arc" or "arc-runners" => ReleaseSource.Integrations
            .Single(x => x.Id == (app.Id == "arc-runners" ? "arc" : app.Id)).Prefix + app.Version,
        "kubearmor" => "v" + app.Version,
        _ => app.Version
    };

    private static IEnumerable<object> Chart(AddOn app, Job job, ExportPlan plan)
    {
        var (repo, chart) = Source(app.Id);
        var git = repo.EndsWith(".git", StringComparison.Ordinal);
        var revision = Revision(app);
        var ns = app.Namespace;
        var name = Release(app);
        object values = app.Id switch
        {
            "arc-runners" => RunnerSetup.Values(new(plan.Target, plan.Scope, plan.Min, plan.Max), job.Name),
            "cpi" => new { config = new { enabled = true, vcenter = plan.Target, datacenter = plan.Scope,
                thumbprint = plan.Thumbprint, secret = new { create = false } } },
            "f5" => new { @namespace = ns, version = "2.20.5", rbac = new { namespaced = true },
                ingressClass = new { isDefaultIngressController = false },
                args = new { bigip_url = plan.Target, bigip_partition = plan.Scope, insecure = false,
                    namespaces = new[] { ns }, pool_member_type = "nodeport", default_ingress_ip = job.Plan.F5Vip } },
            _ when SecurityApps.IsChart(app.Id) => SecurityApps.Values(app.Id, job.Name),
            _ => new Dictionary<string, string>()
        };
        if (plan.Controller == "argo")
        {
            yield return new
            {
                apiVersion = "argoproj.io/v1alpha1", kind = "Application", metadata = new { name, @namespace = "argocd" },
                spec = new
                {
                    project = "default", destination = new { server = "https://kubernetes.default.svc", @namespace = ns },
                    source = new { repoURL = repo, targetRevision = revision, chart = git ? null : chart,
                        path = git ? chart : null, helm = new { releaseName = name, valuesObject = values } },
                    syncPolicy = new { automated = new { prune = false, selfHeal = false },
                        syncOptions = new[] { "ServerSideApply=true", "FailOnSharedResource=true" } }
                }
            };
            yield break;
        }
        var metadata = new { name, @namespace = ns };
        var kind = git ? "GitRepository" : "HelmRepository";
        yield return new { apiVersion = "source.toolkit.fluxcd.io/v1", kind, metadata,
            spec = new { url = repo, interval = "1h", @ref = git ? new { tag = revision } : null } };
        yield return new
        {
            apiVersion = "helm.toolkit.fluxcd.io/v2", kind = "HelmRelease", metadata,
            spec = new
            {
                releaseName = name, interval = "10m", timeout = "7m", targetNamespace = ns, storageNamespace = ns,
                chart = new { spec = new { chart = git ? "./" + chart : chart, version = git ? null : revision,
                    sourceRef = new { kind, name } } }, values
            }
        };
    }
}
