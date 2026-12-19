# Security integrations

Open **Deployment details → Security** to review a cluster, then **Integrations** to choose a component. Each installation is optional. Use one owner for each component. Coordinate with existing GitOps deployments and your security team before granting cluster-wide permissions.

## Before installation

1. Review the [approved releases and digests](Manager/Integrations/Catalog.cs), [chart settings](Manager/Integrations/SecurityApps.cs) and vendor requirements. The version in the catalog is the release or chart version. The controller image may use a different version.
2. Verify target Kubernetes and Talos versions, kernel features, pod admission rules, registry access, scan capacity and compatibility with existing agents on an isolated cluster. A privileged namespace permits host access. Restrict who may create pods or manage resources there.
3. For a direct installation, enter the exact cluster name. The manager checks API access, the target namespace, release digest and common conflicts. A conflict or incomplete rollout pauses the install. Inspect existing resources before retrying. The manager will not remove them.
4. For GitOps, review the generated files before merging. Direct installer preflight checks do not run when a GitOps controller applies the repository. Review in particular existing webhook selectors, privileged namespaces, cluster-scoped resource ownership and SPIRE’s trust domain. Never commit Secret contents.

## What each installation enables

Readiness tracks the listed Kubernetes workloads. A working controller alone cannot demonstrate policy enforcement, protection, compliance or recoverability.

| Component | Scope and follow-up |
| --- | --- |
| [Kyverno](https://github.com/kyverno/kyverno) | Installs four policy controllers in `kyverno`. Start with audit policies. Review reports and test admission failure scenarios before enforcing. |
| [Trivy Operator](https://github.com/aquasecurity/trivy-operator) | Scans workloads from `trivy-system` with two concurrent jobs. Node and cluster compliance checks and global registry Secret access are disabled. Verify private image access separately. Restrict report visibility. |
| [External Secrets Operator](https://github.com/external-secrets/external-secrets) | Installs the operator, certificate controller and webhook in `external-secrets`. Configure a namespaced SecretStore and an ExternalSecret using your provider's least-privilege identity. Cluster stores and push operations are disabled. |
| [cert-manager](https://github.com/cert-manager/cert-manager) | Installs a controller, webhook and CA injector in `cert-manager`. Set up an Issuer and test a Certificate and renewal before routing production traffic. |
| [Falco](https://github.com/falcosecurity/charts) | Runs a DaemonSet in privileged `falco` with the modern eBPF driver, a reduced capability set and the containerd socket. Verify BTF and rule downloads. The driver loader is disabled. Set up alert routing separately. |
| [kube-bench](https://github.com/aquasecurity/kube-bench) | The upstream Job runs once on one scheduled node in privileged `kube-bench`. It uses the host PID namespace and read-only host mounts. Host paths and service layouts can differ on Talos. Review failures and false positives against your OS baseline. Completion means the Job finished. |
| [KubeArmor](https://github.com/kubearmor/KubeArmor) | Installs node agents and a controller with an admission webhook in privileged `kubearmor`. Check BPF LSM support and the containerd socket first. Audit posture is explicit, the relay is disabled and no blocking policy is supplied. |
| [Sigstore Policy Controller](https://github.com/sigstore/policy-controller) | Installs admission checks for signed images in `cosign-system`. Use Cosign in CI to sign images by digest. Decide on trusted keys or identities, configure ClusterImagePolicy, then label a test namespace with `policy.sigstore.dev/include=true`. Verify both allowed and denied images before expanding coverage. |
| [SPIRE](https://github.com/spiffe/helm-charts-hardened) | The upstream beta chart installs a single server, agents and the SPIFFE CSI driver in privileged `spire`. Requires one default storage class and a 1 GiB claim. The local trust domain is the cluster name followed by `.spire.internal`. Register workload identities manually. Automatic registration and OIDC discovery are disabled. Review CA, trust, storage, namespace separation and availability requirements before production or federation. |
| [Velero](https://github.com/vmware-tanzu/velero) | Installs the server in `velero` with cluster-admin access. No storage credentials, snapshot location, node agent or schedule are created. Configure the correct provider plugin, credentials and locations before testing a backup and isolated restore. TCM database and etcd backups are separate. |
| [CrowdStrike Falcon Operator](INTEGRATIONS.md#crowdstrike-falcon-operator) | Installs the operator and definitions. Confirm coverage in Falcon after onboarding sensors separately. |

## Independent review

Run from any shell with kubectl configured for the intended cluster. Keep results private. Run only the commands for installed components.

Check assessment findings and workload reports.

```sh
kubectl -n kube-bench logs job/kube-bench
kubectl get vulnerabilityreports.aquasecurity.github.io -A
kubectl get configauditreports.aquasecurity.github.io -A
```

Check image policy scope and runtime agents.

```sh
kubectl get clusterimagepolicies.policy.sigstore.dev
kubectl get namespaces -l policy.sigstore.dev/include=true
kubectl -n falco get daemonsets
kubectl -n kubearmor get daemonsets
```

Check certificate requests and external secret synchronization without retrieving Secret data.

```sh
kubectl get certificates.cert-manager.io -A
kubectl get externalsecrets.external-secrets.io -A
```

Check SPIRE storage and Velero backup activity.

```sh
kubectl -n spire get pvc
kubectl -n velero get backupstoragelocations.velero.io,backups.velero.io,restores.velero.io
```

## Sources used by GitOps

Direct installations verify SHA-256 before applying a manifest or chart. Kyverno, cert-manager, kube-bench and Falcon exports carry the approved manifest content. The kube-bench Job targets its own namespace. Helm-based exports use the same release name (`talos-` plus the integration ID) and values as direct installs. The controller retrieves the versioned chart from its publisher, outside the manager’s artifact cache.

The following publisher indexes and referenced archives matched the approved digests on 19 December 2026. A version constraint alone cannot prevent a later upstream replacement. For stronger assurance, mirror reviewed artifacts to an immutable repository and review the source changes before merging.

| Publisher index | Chart | Version |
| --- | --- | --- |
| [Aqua](https://aquasecurity.github.io/helm-charts/index.yaml) | trivy-operator | 0.39.0 |
| [External Secrets](https://charts.external-secrets.io/index.yaml) | external-secrets | 3.0.0 |
| [Falco](https://falcosecurity.github.io/charts/index.yaml) | falco | 9.2.2 |
| [KubeArmor](https://kubearmor.github.io/charts/index.yaml) | kubearmor | v1.7.8 |
| [Sigstore](https://sigstore.github.io/helm-charts/index.yaml) | policy-controller | 0.10.8 |
| [SPIFFE Hardened](https://spiffe.github.io/helm-charts-hardened/index.yaml) | spire | 0.31.1 |
| [Velero](https://vmware-tanzu.github.io/helm-charts/index.yaml) | velero | 12.2.6 |

The SPIRE integration uses the maintained hardened repository. KubeArmor uses the publisher’s versioned chart index, with a commit-specific URL and identical digest for direct installation. Its image tags use the chart’s `v` prefix. KubeArmor generates webhook certificates when rendering. Review certificate rotation and rendered differences carefully before syncing from Argo CD.

## Release verification

From the repository root with the pinned SDK and approved CLI tools, download and verify the releases, render charts locally and check expected resource names. The test replaces all Kubernetes access with an isolated adapter. Live admission, kernel, storage, external provider and sensor behavior still need validation.

```sh
dotnet run --project Checks -c Release -- --check-security-releases
```
