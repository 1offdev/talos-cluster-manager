# Reproduce integrations from Git

Use **Deployment details → Integrations → Delivery method** as the original administrator. TCM installs components once. Flux or Argo CD can then reconcile desired state independently. Keep the bootstrap controller and cluster networking outside their own reconciliation directory.

| Method | Effect |
| --- | --- |
| Install directly | An approved background job installs the pinned release on the selected cluster. |
| Export manifests | Preview, copy or download YAML without writing to the cluster or Git. |
| Deploy through GitOps | Review YAML and optionally authorize a new branch, file and draft GitHub pull request. Merging is a separate decision. |
| Verify GitOps ownership | Query Kubernetes, record successful verification in the manager and monitor the integration. No live resources are modified. |

## Build a reusable directory

1. Pick one controller for a dedicated directory such as `clusters/development`. Select **Export to GitOps** beside a recorded installation or start with a new component. Repeat for each add-on. The generator uses the current catalog version, default settings and reviewed input. It cannot reconstruct ad hoc patches, Helm overrides or credentials from a running system. Compare the result with the deployed version before using it.
2. Set up secret delivery separately. Use your approved secret manager, External Secrets Operator or an encrypted workflow with a controller that can decrypt it. Git receives references only. The runner chart needs an existing GitHub Secret. Storage and ingress may need `vsphere-cloud-secret`, `vsphere-config-secret`, `f5-bigip-ctlr-login` or your TLS Secret. Check namespaces and key names in [integration setup](INTEGRATIONS.md) and [runner registration](RUNNERS.md). Keep private infrastructure settings in a restricted repository.
3. Review every file, including RBAC, admission hooks, namespace security labels and chart sources. Raw releases use verified YAML with version annotations on monitored objects. Helm exports use a Flux HelmRelease plus source or an Argo CD child Application. GitOps controllers resolve the pinned chart or tag independently. They need their own network access and trust configuration. A version pin alone does not verify the package digest on the cluster.
4. Put the files directly in the reviewed directory. If it already contains a Kustomize configuration, add each filename to its resources list. The draft publisher never edits an existing file. Avoid duplicate names, conflicting resource IDs and namespace overrides. For an existing install, resolve ownership before merging.
5. Install Flux or Argo CD on a completed cluster, open **Bootstrap GitOps**, select the same path and branch and enable **Sync infrastructure across namespaces**. This omits the Flux target namespace override. For Argo CD it enables server-side apply and shared-resource conflict checks. Existing bootstraps keep their prior settings. Review and adjust those through the controller before adding multi-namespace resources.
6. Once the bootstrap is healthy, use **Verify GitOps ownership** for each add-on. Verification checks the manager-named bootstrap, current reconciliation, inventory, tracking metadata, version evidence and monitored workloads. A successful check records a timestamp. Subsequent workload health checks do not continuously prove ownership. Review any changes to controller tracking conventions or names before retrying a failed check.

### Ordering and reuse

A fresh cluster can automatically install the add-ons in a reconciled directory. Review the environment before reusing a path. VIPs, storage policies, trust domains, URLs, runner names and namespace permissions can differ. Keep distinct cluster settings in separate directories. Pruning is disabled in generated resources. A removed file can leave live objects behind.

Use staged merges or your repository’s dependency mechanisms when one component needs another. Install controllers and let their API definitions become ready before adding custom resources. For example, reconcile MetalLB first and then export its pool and advertisement using the separate checkbox. For unattended rebuilds, keep the pool in a dependent reconciliation stage. Likewise prepare the ARC controller and credential Secret before adding the runner scale set. The manager does not construct a multi-stage dependency graph or provision external services.

### Moving existing workloads

- A Flux HelmRelease keeps the direct Helm release name and storage namespace. Review values and history before allowing reconciliation, which can perform a Helm upgrade.
- Argo CD renders Helm charts and does not own an existing Helm release record. TCM blocks automated draft publication for that handoff. Use Flux, or plan and test the transition separately. A manual export is still available.
- Avoid running two reconcilers on the same resources. Do not uninstall a working release to clear ownership warnings. Some charts generate new credentials or certificates on render. Compare those carefully and supply stable external references where needed.
- Keep the original cluster available during migration testing. Verify application behavior, data access and recovery before switching traffic.

## Draft pull requests

Use an HTTPS clone URL ending in `.git` on GitHub.com or GitHub Enterprise Server. Confirm the host before entering credentials. Use a short-lived token scoped to the intended repository with **Contents** and **Pull requests** read/write permissions. Use a different read-only token for the controller. The repository must support draft PRs and permit new branches. Branch creation can run workflows even before merge.

TCM encrypts the queued request, checks the reviewed digest again, inspects named workloads on the selected cluster and rejects conflicting ownership. These checks do not cover every CRD, admission rule, external dependency or other cluster watching the branch. The worker creates a unique branch from the base, adds a new file and opens a draft. It never merges, overwrites an existing file or changes repository settings. A successful draft is not proof of synchronization.

The latest request per component appears in the delivery workflow. An interrupted write pauses for review. Inspect GitHub for a branch, commit or draft before resubmitting. The worker clears the encrypted payload when it finishes or pauses. Database backups can retain earlier encrypted values. Revoke temporary credentials after use.

## Independent checks

From the infrastructure repository root in a shell, replace the example directory with your own. For a directory with a kustomization file, render the resources locally before merging.

```sh
kubectl kustomize clusters/development
```

With the correct kubeconfig, check the chosen controller.

```sh
kubectl get gitrepositories.source.toolkit.fluxcd.io,kustomizations.kustomize.toolkit.fluxcd.io,helmreleases.helm.toolkit.fluxcd.io -A
```

```sh
kubectl -n argocd get applications.argoproj.io
```

From the manager repository root, verify the pinned release files and render both export formats without contacting a cluster.

```sh
dotnet run --project Checks -c Release -- --check-exports
```
