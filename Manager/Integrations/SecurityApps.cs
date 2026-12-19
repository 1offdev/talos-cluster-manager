namespace Manager;

internal static class SecurityApps
{
    internal static bool IsSecurity(string id) => IsChart(id) || id is "cert-manager" or "kyverno" or "kube-bench" or "falcon";
    internal static bool IsChart(string id) => id is "trivy" or "external-secrets" or "falco" or "kubearmor" or "spire" or "sigstore" or "velero";
    internal static bool Privileged(string id) => id is "falco" or "kube-bench" or "kubearmor" or "spire";

    internal static (string Repo, string Chart) ChartSource(string id) => id switch
    {
        "trivy" => ("https://aquasecurity.github.io/helm-charts/", "trivy-operator"),
        "external-secrets" => ("https://charts.external-secrets.io/", "external-secrets"),
        "falco" => ("https://falcosecurity.github.io/charts/", "falco"),
        "kubearmor" => ("https://kubearmor.github.io/charts/", "kubearmor"),
        "spire" => ("https://spiffe.github.io/helm-charts-hardened/", "spire"),
        "sigstore" => ("https://sigstore.github.io/helm-charts/", "policy-controller"),
        "velero" => ("https://vmware-tanzu.github.io/helm-charts/", "velero"),
        _ => throw new SafeError("Choose a supported security chart.")
    };

    internal static object Values(string id, string cluster) => id switch
    {
        "trivy" => new
        {
            @operator = new
            {
                scanJobsConcurrentLimit = 2, infraAssessmentScannerEnabled = false,
                clusterComplianceEnabled = false, accessGlobalSecretsAndServiceAccount = false
            }
        },
        "external-secrets" => new
        {
            processClusterExternalSecret = false, processClusterPushSecret = false, processPushSecret = false,
            processClusterStore = false, processClusterGenerator = false,
            crds = new
            {
                createClusterExternalSecret = false, createClusterPushSecret = false, createPushSecret = false,
                createClusterSecretStore = false, createClusterGenerator = false
            }
        },
        "falco" => new
        {
            driver = new { kind = "modern_ebpf", modernEbpf = new { leastPrivileged = true }, loader = new { enabled = false } },
            collectors = new
            {
                containerEngine = new
                {
                    engines = new
                    {
                        docker = new { enabled = false }, podman = new { enabled = false },
                        containerd = new { sockets = new[] { "/run/containerd/containerd.sock" } },
                        cri = new { sockets = new[] { "/run/containerd/containerd.sock" } }
                    }
                }
            }
        },
        "kubearmor" => KubeArmor(),
        "spire" => Spire(cluster),
        "sigstore" => new { },
        "velero" => new
        {
            credentials = new { useSecret = false }, backupsEnabled = false, snapshotsEnabled = false, upgradeCRDs = false
        },
        _ => throw new SafeError("Choose a supported security chart.")
    };

    private static object KubeArmor()
    {
        var component = new { image = new { tag = "v" + AddOn.Get("kubearmor").Version } };
        return new
        {
            kubearmor = component, kubearmorInit = component, kubearmorController = component,
            kubearmorRelay = new { enabled = false },
            kubearmorConfigMap = new { defaultFilePosture = "audit", defaultCapabilitiesPosture = "audit", defaultNetworkPosture = "audit" }
        };
    }

    private static object Spire(string cluster)
    {
        if (string.IsNullOrWhiteSpace(cluster)) throw new SafeError("SPIRE requires a cluster name.");
        var trustDomain = cluster + ".spire.internal";
        // Keep the trust root local. Workload registration, federation and OIDC require a separate policy decision.
        return new Dictionary<string, object>
        {
            ["global"] = new
            {
                spire = new
                {
                    clusterName = cluster, trustDomain,
                    caSubject = new { country = "ZZ", organization = cluster, commonName = trustDomain },
                    recommendations = new { enabled = true, namespaceLayout = false, strictMode = true, prometheus = false }
                },
                installAndUpgradeHooks = new { enabled = false }, deleteHooks = new { enabled = false }
            },
            ["spire-server"] = new { controllerManager = new { enabled = false } },
            ["spiffe-oidc-discovery-provider"] = new { enabled = false }
        };
    }
}
