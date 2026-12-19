# GitHub Actions runner scale sets

Use **Deployment details → Integrations** on a completed managed cluster. Actions Runner Controller (ARC) can create an ephemeral runner pod for each job and remove it when the job ends. The scale set changes pod count only. It cannot add VMs or expand cluster capacity.

## Before registration

- Prefer a dedicated cluster for CI. Use trusted private repositories and prevent untrusted pull requests from targeting these runners. Restrict network access, runner groups and access to the runner namespace. Namespace separation alone cannot isolate arbitrary code.
- Check [GitHub’s ARC requirements](https://docs.github.com/en/actions/tutorials/use-actions-runner-controller/authenticate-to-the-api) and the documentation for your GitHub Enterprise Server (GHES) release. Allow the controller, listener and runners to reach GitHub or GHES over trusted HTTPS, and allow image pulls from GHCR. This form assumes existing certificate trust. Private CA injection and registry mirrors need separately reviewed chart configuration.
- Choose a unique cluster name for each GitHub runner group. ARC can connect to an existing GitHub scale set with the same name. Check the destination in GitHub before confirming. TCM checks the Kubernetes cluster for an existing matching scale set.
- Confirm the pinned runner agent is still supported by your GitHub deployment. GitHub can stop dispatching jobs to outdated runners. Plan periodic image reviews and upgrades.

## GitHub permissions

Prefer a GitHub App with short-lived credentials or a dedicated fine-grained PAT where your GitHub version supports it.

| Registration | Fine-grained PAT |
| --- | --- |
| Repository | Repository Administration read and write |
| Organization | Organization Administration read and Self-hosted runners read and write |

For a GitHub App, check the required Metadata, Administration and Self-hosted runners permissions in [GitHub’s ARC authentication guide](https://docs.github.com/en/actions/tutorials/use-actions-runner-controller/authenticate-to-the-api). Confirm the selected installation has access only to the intended repositories.

## Register

1. Install **GitHub Actions Runner Controller** and confirm readiness in `arc-systems`. This step alone registers no runners.
2. Choose **GitHub Actions runner scale set**. Enter the HTTPS page URL for the organization or repository, for example `https://github.example.org/team/project`. Personal repositories use the same URL format. Omit the trailing slash and Git clone suffix.
3. Prefer a pre-created Kubernetes Secret in a dedicated `arc-runners` namespace with no workloads. Use `github_token` for a personal access token (PAT) or `github_app_id`, `github_app_installation_id` and `github_app_private_key` for a GitHub App. For direct installation only, TCM can accept a PAT and create a fresh namespace and `github-config` Secret. The token is encrypted while queued, passed to Kubernetes over standard input and cleared from the queue after use. Only the Secret name enters Helm values. Protect and rotate the Kubernetes Secret separately.
4. Choose the idle minimum and total maximum. Defaults allow zero idle runners and at most two total. TCM limits the maximum to 20. Each runner requests 0.5 CPU and 1 GiB RAM and has limits of 2 CPU and 4 GiB RAM. Registration grants permission to run workflow code on the cluster.
5. Verify the destination and Secret reference, type the exact cluster name and choose **Register runners**. The worker verifies that ARC reports Running for the current generation. Run a trusted test workflow before relying on the scale set.

The GitOps route uses a pre-provisioned Secret reference only. Reconcile the controller and Secret before deploying the scale set, and review the generated name and target for every destination cluster.

## Verify and troubleshoot

In a terminal with this cluster’s kubeconfig, inspect the registrations, listener and runner pods.

```sh
kubectl -n arc-runners get autoscalingrunnersets.actions.github.com
kubectl -n arc-systems get pods
kubectl -n arc-runners get pods
```

Zero runner pods is normal between jobs when the minimum is zero. For an example cluster named `development`, set the following job property in a trusted workflow.

```yaml
runs-on: development-runners
```

The runner uses the pinned multi-architecture `actions-runner` 2.339.1 image with a non-root user, dropped capabilities, no privilege escalation and no automatic service account token. Jobs have no Docker daemon. Container actions, service containers and workflows requiring elevated privileges need a different design.

If registration pauses, inspect GitHub access, trusted certificates, controller events and the Helm release `talos-arc-runners`. Check for any partial registration in GitHub and Kubernetes before retrying. TCM never removes namespaces, credentials or scale sets automatically.
