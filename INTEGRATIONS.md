# Cluster integrations

Sign in as the original local administrator. Open a completed, manager-created cluster and expand **Cluster integrations**. Select a controller, read the prerequisites, enter any dedicated service credentials, type the cluster name and choose **Install integration**. Installing a controller grants cluster permissions. Confirm compatibility with your Kubernetes, vSphere and vendor versions, available capacity, pod security policy and existing CRDs first. Use an isolated test cluster before production.

The manager processes one queued installation at a time, independently of the browser. It verifies API access, the Kubernetes minor version, cluster role creation permission, destination namespace and release digest. The manager needs HTTPS access to GitHub releases, release asset hosts, raw.githubusercontent.com and codeload.github.com. The cluster must reach the container registries listed by each publisher. The URL and SHA-256 pins are in [Catalog.cs](Manager/Integrations/Catalog.cs).

A successful installation records the rollout outcome at that time. It does not continuously verify service functionality. Use the vendor's tools to verify behavior, manage secrets, upgrade or uninstall. The manager protects queued settings with Data Protection and clears them after the operation. Restrict access to Kubernetes Secrets, encrypt them at rest and use dedicated least-privilege accounts. The existing vCenter password is never copied into a controller.

| Component | Version and namespace | Operational details |
| --- | --- | --- |
| vSphere Cloud Provider | Chart 1.37.0 in `kube-system` | Requires Kubernetes 1.37, vCenter on port 443, a datacenter name and trusted colon-separated VMware certificate thumbprint. The controller uses the `vsphere-cloud-secret` Secret. Plan external cloud-provider support in Talos separately. Installation does not change kubelet configuration. Verify node provider IDs. |
| vSphere CSI | 3.8.1 in `vmware-system-csi` | Requires vSphere node provider IDs, three control planes, CNS permissions and snapshot CRDs. Use the corresponding dedicated account and trusted thumbprint. Installs the upstream driver with `vsphere-config-secret` in a privileged namespace. Configure storage classes and test PVC provisioning separately. |
| Envoy Gateway | 1.10.1 in `envoy-gateway-system` | Installs the controller and Gateway API CRDs. Requires a fresh installation. Define GatewayClass, Gateway and routes separately. |
| MetalLB | Chart 0.16.2 in `metallb-system` | Uses a privileged namespace and configures the cluster's reserved IPv4 gateway VIP as a single-address pool with L2 advertisement. Explicitly request pool `talos-gateway` on the intended LoadBalancer Service using `metallb.io/address-pool`. Verify network ownership and avoid competing load balancer controllers. |
| F5 BIG-IP CIS | Chart 0.0.39, image 2.20.5 in `f5-system` | Requires a reserved F5 VIP, validated HTTPS BIG-IP endpoint, AS3, dedicated account and dedicated empty partition outside Common. The controller can modify BIG-IP. Uses NodePort backends, watches only `f5-system` and sets the default ingress address to the reserved VIP. Ingress class `f5` is opt-in. Protect write access to the namespace. |
| GitHub Actions Runner Controller | 0.15.1 in `arc-systems` | Installs the official scale set controller and CRDs. Runner scale sets, GitHub authentication and workflow authorization are separate. |
| Prometheus and Grafana | kube-prometheus-stack 96.2.1 in `monitoring` | Includes privileged node exporters. Internal services and ephemeral metrics storage. Use the generated Grafana Secret and rotate its password. Check scrape targets and configure persistence separately. |
| Argo CD | Chart 10.20.9 in `argocd` | Internal services. Secure the initial administrator credentials and review default project rights. |
| Flux CD | 2.10.2 in `flux-system` | Installs the standard controllers and CRDs. Review controller permissions and network policies. |

## Bootstrap GitOps

After installing Argo CD or Flux, open **Bootstrap GitOps**. Choose an installed controller, supply an HTTPS clone URL ending in `.git`, branch, relative repository directory or `.`, and an existing target namespace. Keep credentials out of the URL. For a private repository use **Private repository** and enter a username and dedicated read-only repository token. Choose **Review first sync**, verify the destination and type the cluster name before **Start GitOps sync**.

**This authorizes the selected repository's current and future contents to change the cluster.** Protect branches and review contributors, remote dependencies and manifests first. The destination namespace is a default. Controllers can apply cluster-scoped objects. Avoid managing the same resources from both controllers. Each controller supports one bootstrap per cluster. Private credentials use a Kubernetes Secret named `<cluster>-bootstrap-git` in the controller namespace.

- Flux creates a GitRepository with a one-minute interval and a Kustomization with a five-minute interval. Both must become Ready. Pruning is disabled.
- Argo CD creates an Application in the default project. Automated sync is enabled with pruning and self-healing disabled. A Synced result confirms desired-state synchronization. Inspect application health separately.

### Inspect and suspend synchronization

On a trusted administrator workstation, use the protected kubeconfig for the intended cluster. Verify your context and replace `example` with the cluster name. Only run the block for the selected controller.

```sh
kubectl config current-context
name=example-bootstrap
```

Inspect Flux and then suspend both reconciliation and source polling if needed.

```sh
kubectl -n flux-system get gitrepositories.source.toolkit.fluxcd.io "$name"
kubectl -n flux-system get kustomizations.kustomize.toolkit.fluxcd.io "$name"
kubectl -n flux-system patch kustomizations.kustomize.toolkit.fluxcd.io "$name" --type=merge -p '{"spec":{"suspend":true}}'
kubectl -n flux-system patch gitrepositories.source.toolkit.fluxcd.io "$name" --type=merge -p '{"spec":{"suspend":true}}'
```

Inspect Argo CD and disable future automated synchronization if needed.

```sh
kubectl -n argocd get applications.argoproj.io "$name"
kubectl -n argocd patch applications.argoproj.io "$name" --type=merge -p '{"spec":{"syncPolicy":{"automated":null}}}'
```

Recheck status after suspending. Changes already applied remain in place. An in-progress reconciliation can continue. For Argo CD inspect any running operation in the controller UI. Rotate or revoke repository access separately if needed. The manager's original installation record remains historical.

## Partial installations and recovery

A restart pauses an interrupted operation. Database recovery pauses queued and running installations. An unsuccessful or timed-out operation can leave Kubernetes resources and active external controllers behind, including a GitOps sync. No automatic deletion or reapplication occurs. Confirm the target cluster and inspect the namespace, CRDs, RBAC, events and Helm state. For example, to inspect Argo CD without printing secret data, run the following.

```sh
kubectl -n argocd get deployments,statefulsets,pods
kubectl -n argocd get events --sort-by=.metadata.creationTimestamp
helm -n argocd list --all
kubectl get crds
```

Use vendor recovery procedures and verify BIG-IP, storage or network side effects where applicable. Retry through the manager only when the failed operation left no conflicting resources or you have safely removed them. Existing installations cannot be adopted. A successful external repair does not rewrite the manager record.

## Verification scope

Deterministic checks cover authorization prerequisites, queue conflicts, restored pause, digest rejection, protected settings and command construction. All nine release artifacts were downloaded and hash-checked. The six Helm charts were rendered offline with Helm 4.3.3 using generated settings and Kubernetes 1.37.1. Browser verification used synthetic credentials, inventory and failures. Live controller installation, Git synchronization, registry access, external storage, routing and load balancing were not exercised.
