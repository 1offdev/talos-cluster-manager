using System.Text.RegularExpressions;

namespace Manager;

internal record AddOn(string Id, string Label, string Version, string Namespace, string Url, string Sha256, string Impact)
{
    internal static readonly AddOn[] Catalog =
    [
        new("storage", "vSphere storage class", "v1", "", "", "",
            "Requires the installed vSphere CSI driver and an existing vCenter storage policy. Future claims explicitly selecting this class can provision disks. Released volumes are retained."),
        new("listener", "Envoy HTTPS listener", "v1", "talos-ingress", "", "",
            "Publishes HTTPS on the reserved gateway VIP through MetalLB. Requires Envoy Gateway, MetalLB and a matching TLS Secret in the existing talos-ingress namespace. Only HTTPRoutes in that namespace may attach."),
        new("argo-sync", "Argo CD repository", "1", "argocd", "", "", "Requires Argo CD."),
        new("flux-sync", "Flux CD repository", "1", "flux-system", "", "", "Requires Flux CD."),
        new("cpi", "vSphere Cloud Provider", "1.37.0", "kube-system",
            "https://github.com/kubernetes/cloud-provider-vsphere/releases/download/vsphere-cpi-chart-1.37.0/vsphere-cpi-1.37.0.tgz",
            "e72107e096bea61f239af1e7dd0fd3f431b28c3d123a54370830fce0123911f4",
            "Requires Kubernetes 1.37, vCenter on port 443 and a dedicated account. Configure external cloud provider support in Talos for node initialization. This does not reconfigure kubelets."),
        new("csi", "vSphere CSI driver", "3.8.1", "vmware-system-csi",
            "https://raw.githubusercontent.com/kubernetes-sigs/vsphere-csi-driver/v3.8.1/manifests/vanilla/vsphere-csi-driver.yaml",
            "d244011d3a82fd82213a911ce8892f2784f4f02aba5c1d8fc95197eb851037c8",
            "Requires vSphere provider IDs on every node, CNS permissions, snapshot CRDs and three control planes. Creates a privileged namespace. StorageClass selection remains with the operator."),
        new("gateway", "Envoy Gateway", "1.10.1", "envoy-gateway-system",
            "https://github.com/envoyproxy/gateway/releases/download/v1.10.1/install.yaml",
            "fee298f4b50aecf1e61a356ca89df7efa12b07e897ed1e1a86f57e9fbe0ffb70",
            "Installs Gateway API definitions and the Envoy controller. Requires a cluster without conflicting CRDs. No routes or listeners are published."),
        new("metallb", "MetalLB", "0.16.2", "metallb-system",
            "https://github.com/metallb/metallb/releases/download/metallb-chart-0.16.2/metallb-0.16.2.tgz",
            "96667a810bdf9b9d1e6d320af16a4e66c63ba56301bc21005e645cd7a1c298a4",
            "Creates a privileged namespace and advertises the reserved gateway VIP on layer 2 for services explicitly requesting its pool. Verify the reservation and network first."),
        new("f5", "F5 BIG-IP Container Ingress Services", "0.0.39", "f5-system",
            "https://raw.githubusercontent.com/F5Networks/charts/gh-pages/stable/f5-bigip-ctlr-0.0.39.tgz",
            "8e19ce0608214a8ae3fb4cdbb8dd022e2612c785d0ce99a67c68417a7152723e",
            "CIS 2.20.5 can change BIG-IP configuration. Use a dedicated empty partition, trusted BIG-IP certificate, AS3 and a dedicated account. Only watches f5-system. Uses the reserved F5 VIP for default ingress."),
        new("arc", "GitHub Actions Runner Controller", "0.15.1", "arc-systems",
            "https://codeload.github.com/actions/actions-runner-controller/tar.gz/refs/tags/gha-runner-scale-set-0.15.1",
            "23496beddf75bafb4231f179c85acc8877770924915861d098c71b6c8a0bacc3",
            "Installs the scale set controller and CRDs. Runner registration and workflow execution require separate runner scale sets."),
        new("metrics", "Prometheus and Grafana", "96.2.1", "monitoring",
            "https://github.com/prometheus-community/helm-charts/releases/download/kube-prometheus-stack-96.2.1/kube-prometheus-stack-96.2.1.tgz",
            "16d64973df914b5c316bdf647dd849212592ce9e5891edbf120db3c2bec7f787",
            "Installs kube-prometheus-stack including privileged node exporters. Internal services only. Metrics storage is ephemeral. Retrieve Grafana credentials from the generated Kubernetes Secret."),
        new("argo", "Argo CD", "10.20.9", "argocd",
            "https://github.com/argoproj/argo-helm/releases/download/argo-cd-10.20.9/argo-cd-10.20.9.tgz",
            "4846e5bd8707a226d486056bd022e3bb771f1fbd9aebc98e34f74516f76423e8",
            "Installs Argo CD and CRDs. Internal services only. Configure repositories and applications in Argo CD."),
        new("flux", "Flux CD", "2.10.2", "flux-system",
            "https://github.com/fluxcd/flux2/releases/download/v2.10.2/install.yaml",
            "428a968ef6b2bcb3c2b9b99ec03add8cf2384374c2df3fedb2e8c32e3c8fc374",
            "Installs Flux controllers and CRDs. No Git credentials or reconciliation sources are created.")
    ];

    internal string[] Dependencies => Id switch
    {
        "storage" => ["csi"],
        "listener" => ["gateway", "metallb"],
        "argo-sync" => ["argo"],
        "flux-sync" => ["flux"],
        _ => []
    };

    internal static AddOn Get(string id) => Catalog.SingleOrDefault(x => x.Id == id) ?? throw new SafeError("Select a supported integration.");
}

public record IntegrationOptions(string User = "", string Password = "", string Target = "", string Scope = "", string Thumbprint = "", GitSource? Git = null)
{
    public override string ToString() => "Integration settings (redacted)";

    internal void Validate(AddOn app, Job job)
    {
        if (job.Status != "Complete" || job.Plan.Imported || job.Plan.Maintenance != null || job.Plan.Upgrade != null || job.Kubeconfig == null)
            throw new SafeError("Select a completed managed cluster with no maintenance pending.");
        ValidateService(app.Id, job.Plan);
        if (app.Id is "flux-sync" or "argo-sync")
        {
            GitOps.Validate(job, app, Git);
            return;
        }
        if (app.Id == "metallb" && job.Plan.GatewayVip == null)
            throw new SafeError("This cluster needs a reserved gateway VIP for MetalLB.");
        if (app.Id is not ("cpi" or "csi" or "f5")) return;
        if (string.IsNullOrWhiteSpace(User) || Password.Length == 0 || User.Length > 254 || Password.Length > 1024 ||
            User.Any(char.IsControl) || Password.Any(char.IsControl))
            throw new SafeError("Enter dedicated service credentials without control characters.");
        if (app.Id == "f5")
        {
            if (job.Plan.F5Vip == null || !Regex.IsMatch(Scope, @"\A[A-Za-z][A-Za-z0-9_-]{0,63}\z") ||
                Scope.Equals("Common", StringComparison.OrdinalIgnoreCase) ||
                !Uri.TryCreate(Target, UriKind.Absolute, out var u) || u.Scheme != "https" || u.UserInfo != "" ||
                u.PathAndQuery != "/" || u.Fragment != "" || u.IsLoopback || Target != u.GetLeftPart(UriPartial.Authority))
                throw new SafeError("Use a reserved F5 VIP, HTTPS origin without trailing slash and dedicated partition outside Common.");
            return;
        }
        if (app.Id == "cpi" && !job.Plan.KubernetesVersion.TrimStart('v').StartsWith("1.37.", StringComparison.Ordinal))
            throw new SafeError("This CPI release requires Kubernetes 1.37.");
        if (app.Id == "csi" && job.Plan.ControlCount < 3)
            throw new SafeError("This driver manifest requires at least three control planes.");
        if (!Regex.IsMatch(Scope, @"\A[A-Za-z0-9][A-Za-z0-9_. -]{0,100}\z") ||
            !Regex.IsMatch(Thumbprint, @"\A([A-Fa-f0-9]{2}:){19}[A-Fa-f0-9]{2}\z"))
            throw new SafeError("Enter a datacenter name and the trusted, colon-separated SHA-1 certificate thumbprint used by VMware.");
    }

    internal void ValidateService(string app, Plan plan)
    {
        if (app == "storage")
        {
            if (Scope.Length is < 1 or > 128 || Scope.Trim() != Scope || Scope.Any(char.IsControl))
                throw new SafeError("Enter an existing vCenter storage policy name without leading or trailing spaces.");
            return;
        }
        if (app == "listener")
        {
            if (plan.GatewayVip == null) throw new SafeError("Reserve a gateway VIP before exposing HTTPS.");
            const string dnsLabel = @"\A[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?\z";
            if (Target.Length > 253 || !Target.Contains('.') || Uri.CheckHostName(Target) != UriHostNameType.Dns ||
                !Target.Split('.').All(label => Regex.IsMatch(label, dnsLabel)) || !Regex.IsMatch(Scope, dnsLabel))
                throw new SafeError("Enter a lower-case DNS hostname and the name of a TLS Secret (one DNS label).");
            return;
        }
    }
}
