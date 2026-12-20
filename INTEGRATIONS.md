# Cluster integrations

See [GitOps export and adoption](GITOPS-ADOPTION.md), [security checks](SECURITY-REVIEW.md), [security controllers](SECURITY-INTEGRATIONS.md), [Cilium and Hubble](CILIUM.md) and [GitHub Actions runners](RUNNERS.md).

Sign in as the original local administrator. Open a completed, manager-created cluster and select **Integrations**. Select a controller, read the prerequisites, enter any dedicated service credentials, type the cluster name and choose **Install integration**. Installing a controller grants cluster permissions. Confirm compatibility with your Kubernetes, vSphere and vendor versions, available capacity, pod security policy and existing CRDs first. Use an isolated test cluster before production.

The manager processes one queued installation at a time, independently of the browser. It verifies API access, the Kubernetes minor version, cluster role creation permission, destination namespace and release digest. The manager needs HTTPS access to GitHub releases, release asset hosts, raw.githubusercontent.com and codeload.github.com. The cluster must reach the container registries listed by each publisher. The URL and SHA-256 pins are in [Catalog.cs](Manager/Integrations/Catalog.cs).

A successful installation records the rollout outcome at that time. Background checks read current controller status from Kubernetes. Test the actual service separately. Use the vendor's tools to verify behavior, manage secrets, upgrade or uninstall. The manager protects queued settings with Data Protection and clears them after the operation. Restrict access to Kubernetes Secrets, encrypt them at rest and use dedicated least-privilege accounts. The existing vCenter password is never copied into a controller.

| Component | Version and namespace | Operational details |
| --- | --- | --- |
| vSphere Cloud Provider | Chart 1.37.0 in `kube-system` | Requires Kubernetes 1.37, vCenter on port 443, a datacenter name and trusted colon-separated VMware certificate thumbprint. The controller uses the `vsphere-cloud-secret` Secret. Plan external cloud-provider support in Talos separately. Installation does not change kubelet configuration. Verify node provider IDs. |
| vSphere CSI | 3.8.1 in `vmware-system-csi` | Requires vSphere node provider IDs, three control planes, CNS permissions and snapshot CRDs. Use the corresponding dedicated account and trusted thumbprint. Installs the upstream driver with `vsphere-config-secret` in a privileged namespace. The optional vSphere storage class workflow below creates a class. Test PVC provisioning separately. |
| Envoy Gateway | 1.10.1 in `envoy-gateway-system` | Installs the controller and Gateway API CRDs. Requires a fresh installation. The optional HTTPS workflow below creates GatewayClass and Gateway resources. Supply your own routes. |
| MetalLB | Chart 0.16.2 in `metallb-system` | Uses a privileged namespace and configures the cluster's reserved IPv4 gateway VIP as a single-address pool with L2 advertisement. Explicitly request pool `talos-gateway` on the intended LoadBalancer Service using `metallb.io/address-pool`. Verify network ownership and avoid competing load balancer controllers. |
| F5 BIG-IP CIS | Chart 0.0.39, image 2.20.5 in `f5-system` | Requires a reserved F5 VIP, validated HTTPS BIG-IP endpoint, AS3, dedicated account and dedicated empty partition outside Common. The controller can modify BIG-IP. Uses NodePort backends, watches only `f5-system` and sets the default ingress address to the reserved VIP. Ingress class `f5` is opt-in. Protect write access to the namespace. |
| [CrowdStrike Falcon Operator](#crowdstrike-falcon-operator) | 1.16.1 in `falcon-operator` | Controller and five cluster-wide definitions only. Sensor deployment and coverage verification are separate. |
| GitHub Actions Runner Controller | 0.15.1 in `arc-systems` | Installs the official scale set controller and CRDs. Choose **Set up runners** after rollout to register a scale set. |
| Prometheus and Grafana | kube-prometheus-stack 96.2.1 in `monitoring` | Includes privileged node exporters. Internal services and ephemeral metrics storage. Use the generated Grafana Secret and rotate its password. Check scrape targets and configure persistence separately. |
| Argo CD | Chart 10.20.9 in `argocd` | Internal services. Secure the initial administrator credentials and review default project rights. |
| Flux CD | 2.10.2 in `flux-system` | Installs the standard controllers and CRDs. Review controller permissions and network policies. |

## CrowdStrike Falcon Operator

1. Review the [pinned release](https://github.com/CrowdStrike/falcon-operator/releases/tag/v1.16.1) with your security team. The operator can read and modify Secrets across namespaces. Restrict who can create Falcon resources. Allow nodes to pull the operator image from `quay.io`.
2. Select **CrowdStrike Falcon Operator** in **Integrations** and confirm the cluster name. No Falcon credentials are required. TCM checks for existing manifest objects before creation. If installation pauses, inspect any partial resources before retrying. Coordinate with existing GitOps owners to avoid duplicate management.
3. Check operator readiness and list any component requests using the target cluster’s kubeconfig in a terminal.

```sh
kubectl -n falcon-operator get deployment/falcon-operator-controller-manager
kubectl get falconadmissions,falconcontainers,falcondeployments,falconimageanalyzers,falconnodesensors -o name
```

An empty resource list is expected after a fresh install. A healthy operator alone provides no sensor coverage. Verify licensing, Talos kernel support and workload policies with CrowdStrike. Deploy approved components separately using the [vendor guides](https://github.com/CrowdStrike/falcon-operator/tree/v1.16.1/docs/resources) and Kubernetes Secret references. Verify coverage in Falcon. Review the [January 2027 Cluster Guard transition](https://github.com/CrowdStrike/falcon-operator/blob/main/FALCON_CLUSTER_GUARD.md) before adopting the standalone Linux DaemonSet, admission controller or runtime image assessment.

## Check integration health

Open **Cluster integrations** on the completed managed cluster. The current result appears above the historical installation record. An attention count in the heading includes paused operations and current health issues. The manager reads named resources in the background about every 30 seconds. The page refreshes those results every five seconds. Large fleets or slow APIs can delay checks. Results older than two minutes are stale. Samples are held in memory and repopulated after restart.

Checks cover expected deployment, StatefulSet and DaemonSet generations, desired replicas, readiness and rollout status. The Prometheus check also reads its Available condition. A healthy result confirms only the monitored Kubernetes objects. It cannot establish successful cloud, ingress, storage, repository or monitoring traffic. Check the controller's own diagnostics for details.

- **Flux** shows the GitRepository and Kustomization Ready conditions, fetched revision and last applied revision. The manager checks both observed generations and compares the full commit IDs. It shows only the first twelve hexadecimal characters. A revision difference can be normal while reconciliation catches up. A suspended resource is identified separately. A controller's previous Ready result cannot establish that the remote repository is currently reachable.
- **Argo CD** shows Application sync and health, compared revision, auto-sync mode and last reconciliation time. A missing comparison time, a time over ten minutes old or one more than a minute ahead of the manager clock is marked stale. A Synced application can still be unhealthy.
- **Unavailable** means the manager could not verify the objects. Check API access, credentials, resource definitions and read permissions. **Missing** indicates the named objects were absent from a successful read. Check paused jobs for partial changes even if resources look ready. Existing resources are never automatically adopted.
- **Alerts → Configure alerts → Integration health and GitOps sync** controls the fleet-wide rule. A problem on an installed component counts toward the selected consecutive-check threshold. A successful sample clears the alert. Intentional suspension by itself and paused installation records do not trigger this rule. Existing webhook settings apply. The manager never forwards repository URLs, credentials, manifest bodies or controller messages.

## Create a vSphere storage class

1. Install vSphere CSI. Confirm driver registration, topology support and access to the intended vCenter storage policy on eligible datastores.
2. Choose **vSphere storage class** in **Cluster integrations**. Enter the existing policy name exactly. Choose **Review configuration**, inspect the class and type the cluster name before **Create storage class**.
3. The manager verifies driver readiness, asks the API server for an admission dry run, creates one cluster-scoped class and verifies its recorded settings. The non-default class is named `<cluster>-vsphere`. Set `spec.storageClassName` on a new claim to use it.

The class uses `csi.vsphere.vmware.com`, the supplied `storagepolicyname`, `WaitForFirstConsumer` binding and `Retain` reclamation. Creating it does not allocate a volume or verify the vCenter policy. A subsequent claim and consumer can allocate billable storage. Retained volumes require operator review and cleanup after claims are deleted. Health checks confirm the class still targets the driver with a policy and the expected binding and retention settings. Validate actual reads, writes and recovery on an isolated test volume.

## Publish an HTTPS listener

1. Confirm the cluster has a reserved gateway VIP and that MetalLB can announce it on the intended layer 2 network. Install both **Envoy Gateway** and **MetalLB**. Confirm no competing address owner or load balancer exists.
2. Prepare a locked-down `talos-ingress` namespace with no HTTPRoutes and an existing `kubernetes.io/tls` Secret there. Verify its certificate chain, expiry and hostname independently. Restrict who can modify routes, certificates and gateways. Route authors can publish traffic through this listener.
3. Choose **Envoy HTTPS listener**. Enter one lower-case DNS hostname and the TLS Secret name. Choose **Review configuration**, verify the reserved address and hostname, then type the cluster name and choose **Publish HTTPS listener**. This can expose TCP 443 on the network.
4. The manager checks controller readiness, Secret type, route isolation, existing GatewayClass references and the single-address MetalLB pool. The installer stops if the inventory exceeds 100 Gateways. It submits admission dry runs before creating a GatewayClass and Gateway, both named `<cluster>-envoy`. The Gateway requests the reserved VIP through MetalLB annotations. It permits HTTPRoutes in the same namespace only.
5. Check the reported address, listener status, TLS handshake and DNS. No DNS records, routes or backend services are created. Configure an HTTPRoute separately, for example through a reviewed GitOps change. Verify routing and application behavior before directing users to the endpoint.

On a trusted workstation with the intended kubeconfig, replace `example` with the managed cluster name.

```sh
kubectl config current-context
kubectl get storageclass example-vsphere
kubectl get gatewayclass.gateway.networking.k8s.io example-envoy
kubectl -n talos-ingress describe gateway.gateway.networking.k8s.io example-envoy
kubectl -n envoy-gateway-system get services
```

The manager checks the GatewayClass controller and acceptance, Gateway acceptance and programming, the single reserved VIP, HTTPS listener and reference resolution. A timeout can leave an active listener. Inspect it before retrying.

## Bootstrap GitOps

Open **Infrastructure → GitOps** as the local administrator. Filter by cluster or controller and select Flux or Argo CD. Review installation and sync separately. The list covers up to 200 recently changed records. Use **Inspect with the CLI** to check the selected cluster independently.

**Monitor only** reads controller workloads in `flux-system` and `argocd` using the imported kubeconfig. When workloads are found, TCM also checks the named `<cluster>-bootstrap` sync resources. **Not detected** means no standard names matched. **Partial match** means some expected resources were found. **Unavailable** means the check could not complete. Custom deployments may use different names or namespaces. The observations do not recover installer versions, transfer ownership or enable changes. Use **Needs attention** to review problems on imports. Installation alerts apply to managed clusters.

During review, **Preview Kubernetes resources** shows the JSON resource list that starts reconciliation. It omits the repository credential Secret. For manual use, configure private repository access separately and check the current kubectl context before applying anything. After bootstrap the controller runs inside Kubernetes and continues while the manager is offline.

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

Deterministic checks cover authorization prerequisites, queue conflicts, restored pause, digest rejection, protected settings, controller health, GitOps revision drift, admission failures, VIP mismatches, alert lifecycle and command construction. See [verification results](FINAL-REPORT.md) for release digest and chart rendering checks. Browser verification used synthetic credentials, inventory, controller status and service admission responses. It exercised review, cancellation, confirmation, error and mobile layouts. Live controller installation, Git synchronization, registry access, external storage, routing and load balancing were not exercised.


## API references

- [Kubernetes storage classes](https://kubernetes.io/docs/concepts/storage/storage-classes/) and the [vSphere CSI policy parameter](https://github.com/kubernetes-sigs/vsphere-csi-driver/blob/v3.8.1/example/vanilla-k8s-RWM-filesystem-volumes/example-sc.yaml)
- [Envoy Gateway HTTPS](https://github.com/envoyproxy/gateway/blob/v1.10.1/site/content/en/latest/tasks/security/secure-gateways.md), [Gateway infrastructure annotations and status](https://github.com/envoyproxy/gateway/blob/v1.10.1/internal/gatewayapi/testdata/gateway-infrastructure.out.yaml) and [MetalLB address selection](https://github.com/metallb/metallb/blob/v0.16.2/website/content/usage/_index.md)
- [Flux GitRepository](https://github.com/fluxcd/source-controller/blob/main/api/v1/gitrepository_types.go), [Flux Kustomization](https://github.com/fluxcd/kustomize-controller/blob/main/api/v1/kustomization_types.go) and [Argo CD Application](https://github.com/argoproj/argo-cd/blob/master/pkg/apis/application/v1alpha1/types.go)
