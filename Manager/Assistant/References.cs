using System.Text.RegularExpressions;

namespace Manager;

// Search only the static installation catalog. Installed state, endpoints and credentials are never inputs.
internal static class References
{
    private static string Purpose(string id) => id switch
    {
        "storage" => "A storage class tells Kubernetes which vSphere policy to use when an application requests a persistent disk.",
        "listener" => "An HTTPS listener accepts encrypted traffic on a Gateway and passes it to matching application routes.",
        "argo-sync" or "flux-sync" => "A repository connection tells the controller where to read the desired cluster configuration.",
        "cpi" => "The cloud provider links Kubernetes nodes with their vSphere VM identities.",
        "csi" => "The storage driver lets Kubernetes create and attach persistent vSphere volumes for applications.",
        "gateway" => "Envoy Gateway routes incoming traffic to services using Kubernetes Gateway API rules.",
        "metallb" => "MetalLB gives Kubernetes services reachable IP addresses on networks without a cloud load balancer.",
        "f5" => "F5 BIG-IP is an external load balancer that can route application traffic to your cluster.",
        "kyverno" => "Kyverno checks Kubernetes resources against policies you define. For example, a policy can flag containers running as root.",
        "trivy" => "Trivy Operator reports known vulnerabilities in workload images and insecure Kubernetes settings.",
        "external-secrets" => "External Secrets Operator copies selected values from an external secrets manager into Kubernetes Secrets.",
        "cert-manager" => "cert-manager requests and renews TLS certificates from an issuer you configure.",
        "falco" => "Falco detects suspicious runtime activity such as a shell opening inside a container.",
        "kube-bench" => "kube-bench compares Kubernetes settings with the CIS security benchmark.",
        "kubearmor" => "KubeArmor can restrict what processes, files and network resources a workload can use.",
        "sigstore" => "Sigstore helps enforce which signed container images are allowed to run.",
        "spire" => "SPIRE gives workloads short-lived identities so services can authenticate each other.",
        "velero" => "Velero backs up Kubernetes resources and can protect persistent data with compatible storage plugins.",
        "falcon" => "The CrowdStrike Falcon Operator manages Falcon security components in Kubernetes.",
        "arc" => "Actions Runner Controller manages self-hosted GitHub Actions runners on Kubernetes.",
        "arc-runners" => "A runner scale set starts temporary pods as GitHub Actions jobs arrive.",
        "metrics" => "Prometheus collects metrics. Grafana displays them in dashboards.",
        "argo" => "Argo CD compares your cluster with application definitions in Git and can synchronize changes.",
        "flux" => "Flux watches sources such as Git repositories and applies the declared Kubernetes configuration.",
        _ => ""
    };

    private static readonly HelpTopic[] Integrations = AddOn.Catalog.Select(app =>
    {
        var keywords = app.Id switch
        {
            "f5" => "bigip big-ip cis load balancer partition as3",
            "csi" => "persistent volume disks storage",
            "arc" => "self hosted runners",
            "metrics" => "metrics prometheus grafana",
            _ => ""
        };
        return new HelpTopic("addon:" + app.Id, app.Label, $"{Purpose(app.Id)} {app.Impact}".Trim(),
            "Deployment details → Integrations → " + app.Label, app.Id + " " + keywords, []);
    }).ToArray();

    internal static readonly HelpTopic[] All = [.. Knowledge.Topics, .. FieldGuide.All, .. Integrations];

    private static readonly HashSet<string> FollowUpWords = new((
        "is do can does should how what which i we you to it this one that there the an a for be in my cluster " +
        "really need needed optional required skip use install installed enable enabled version configure setup leave " +
        "blank more tell me work safe change about running partition permissions").Split(' '));

    internal static HelpReply? Resolve(string question, HelpTopic? previous)
    {
        var text = question.ToLowerInvariant();
        var f5 = Regex.IsMatch(text, @"\b(f5|big[ -]?ip)\b");
        var words = Regex.Matches(text, @"[a-z0-9]+").Select(m => m.Value).ToHashSet();
        var named = AddOn.Catalog.FirstOrDefault(app =>
            text.Contains(app.Label, StringComparison.OrdinalIgnoreCase) ||
            (app.Id.Length >= 3 && app.Id is not ("gateway" or "storage" or "metrics" or "listener") && words.Contains(app.Id)));
        var followUp = words.Count > 0 && words.IsSubsetOf(FollowUpWords) &&
            words.Overlaps(["it", "that", "this", "one", "more", "version", "required", "optional", "partition", "permissions"]);
        var id = f5 ? "f5" : named?.Id;
        id ??= words.Contains("grafana") || words.Contains("prometheus") ? "metrics" :
            words.Contains("crowdstrike") ? "falcon" : null;
        if (id == null && followUp && previous?.Id.StartsWith("addon:") == true) id = previous.Id[6..];
        if (id == null) return null;
        var item = AddOn.Catalog.Single(a => a.Id == id);
        var entry = Integrations.Single(t => t.Id == "addon:" + id);
        if (Regex.IsMatch(text, @"\b(version|installed|running|enabled)\b"))
        {
            var version = item.Url == "" ? "" : $"The TCM catalog lists {item.Label} {item.Version}. ";
            return new(entry with { Answer = version + "Check the selected cluster’s Integrations panel for its actual installation status. A catalog entry alone does not confirm installation." }, [entry]);
        }
        if (id != "f5")
        {
            if (followUp && words.Contains("more"))
                return new(entry with { Answer = item.Impact }, [HelpContext.Topic("integrations")!]);
            if (Regex.IsMatch(text, @"\b(install|deploy|enable|setup|configure)\b"))
                return new(entry with { Answer = $"Open Integrations on the completed cluster and review {item.Label} before confirming installation. {item.Impact}" }, [HelpContext.Topic("integrations")!]);
            if (followUp || Regex.IsMatch(text, @"\b(what is|what does|explain|stuff|tell me about|mean)\b") &&
                !words.Overlaps(["token", "repository", "sync", "credentials", "gitops"]))
                return new(entry, [HelpContext.Topic("integrations")!]);
            return null;
        }
        var gateway = HelpContext.Topic("gateway")!;
        var details = Regex.IsMatch(text, @"\b(cis|configure|install|setup|partition|as3|enable|prerequisites|permissions|more)\b");
        var answer = details
            ? "The optional F5 controller lets Kubernetes Ingress resources configure an existing BIG-IP load balancer. " + entry.Answer
            : (followUp ? "No F5 equipment is required to deploy a Talos cluster." : Purpose("f5")) +
                " If you don’t use BIG-IP, leave the F5 VIP blank and skip the integration. You still need a reserved Kubernetes API VIP. Entering an F5 address only records a reservation.";
        var source = details ? entry.Source : "Create cluster → Advanced settings → F5 virtual server VIP";
        return new(entry with { Title = "F5 BIG-IP", Answer = answer, Source = source }, [details ? gateway : entry]);
    }
}
