# Pod networking

In **Cluster settings → Advanced settings → Pod network**, Flannel remains the default. Cilium 1.20.6 and Hubble Relay are an opt-in lab configuration. The [upstream compatibility matrix](https://github.com/cilium/cilium/blob/v1.20.6/Documentation/network/kubernetes/compatibility.rst) lists Kubernetes 1.33 through 1.36. The Helm chart permits 1.37 but that combination requires local testing. Clone and YAML template workflows preserve the network choice. Each deployment requires a new acknowledgment.

The installer follows [Talos Cilium guidance](https://docs.siderolabs.com/kubernetes-guides/cni/deploying-cilium). It removes the Flannel manifest before bootstrap, retains kube-proxy and uses Kubernetes IPAM, existing BPF and cgroup mounts, and restricted Linux capabilities. It verifies and renders the [pinned chart](Manager/Talos/CiliumBootstrap.cs) before VM import. The manager supports mirrors and manual chart uploads under **Software sources**. Nodes need access to quay.io and node-to-node VXLAN (UDP 8472) and Hubble (TCP 4244). Restrict those ports to trusted nodes.

After etcd bootstrap the manager waits for the API, records installation intent, installs the Helm release and verifies Cilium, Envoy, the operator and Relay before expecting Ready nodes. This must precede GitOps bootstrap. Never install a second CNI through a reconciled infrastructure directory. Manage future CNI upgrades independently.

## Verification and recovery

Use a terminal with the target kubeconfig selected. Confirm the context before troubleshooting.

```sh
kubectl config current-context
helm -n kube-system history cilium
kubectl -n kube-system get daemonsets,deployments,pods -o wide
```

Retry checks the saved release description, version, deployed status and rollout. If the install outcome is unknown it never repeats the Helm mutation. Inspect any partial objects and consult the cluster administrator before recovery. Avoid deleting a CNI from an active cluster.

Hubble Relay requires mutual TLS. No public dashboard is exposed. Plan certificate rotation before the default one-year validity expires. To inspect one agent’s recent flows with permission to run commands in its pod, keep output private.

```sh
kubectl -n kube-system exec ds/cilium -c cilium-agent -- hubble observe --last 10
```

## Migrating workloads

1. In **Deployment details → Overview**, choose **Check migration risks**. The read-only scan identifies common network agents by name and reviews node readiness, volume claims, network policy counts and disruption budgets. Verify external storage, traffic and dependencies separately.
2. Arrange current etcd and workload backups and test restoration. Reserve a different API VIP and isolated load balancer addresses. Create a parallel cluster and confirm cross-node traffic, DNS, egress, service routing, policy enforcement and Hubble visibility.
3. Reconcile reviewed manifests with distinct environment settings. Restore copies of data without mounting live volumes on both clusters. Stop writes and synchronize final changes before cutover.
4. Switch traffic, verify application health and monitor errors. Keep the old cluster and a tested data rollback plan until acceptance. The manager never replaces an active CNI in place.
