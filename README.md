<h1><img src="Manager/wwwroot/brand.svg" width="40" height="40" align="absmiddle" alt="" /> Talos Cluster Manager</h1>

Create and manage Talos Kubernetes clusters on VMware vCenter from a self-hosted Blazor application. The manager uses a background worker and SQLite to retain progress across browser sessions and restarts.

**Development status** · Work in progress. Test against disposable infrastructure before production use. See [known limitations and verification results](FINAL-REPORT.md). This is an independent project.

[Roadmap](ROADMAP.md) · [Lab checklist](LAB-CHECKS.md) · [Operator guide](OPERATIONS.md)

## Quick install with Docker Compose

Use Docker with Compose v2.24.4 or newer on Linux AMD64, Linux ARM64 or Docker Desktop. The [published image](https://github.com/1offdev/talos-cluster-manager/pkgs/container/talos-cluster-manager) includes the pinned command-line tools. No repository clone or local build is needed.

**[Download compose.yaml](https://raw.githubusercontent.com/1offdev/talos-cluster-manager/main/compose.yaml)** · **[Download .env](https://raw.githubusercontent.com/1offdev/talos-cluster-manager/main/.env.example)**

Save both files in a new directory, naming the second file `.env`. It comes preconfigured for the current preview on localhost. Or copy this block to download both files and start the manager in one step.

```sh
mkdir talos-manager && cd talos-manager &&
base=https://raw.githubusercontent.com/1offdev/talos-cluster-manager/main &&
curl -fsSL "$base/compose.yaml" -o compose.yaml &&
curl -fsSL "$base/.env.example" -o .env &&
docker compose up -d --no-build --pull always --wait &&
docker compose exec -T manager cat /state/data/setup-token
```

If you downloaded the files manually, run the last two commands in their directory. Open **[http://localhost:5080](http://localhost:5080)** and use the one-time token to create your administrator. Enter vCenter credentials in the app.

**Compose says the service is not running?** If the setup page opens, [read the token directly from the running container](OPERATIONS.md#find-the-setup-token-in-docker).

**HTTPS reverse proxy** · For Traefik, Nginx or Nginx Proxy Manager, follow the [proxy guide](REVERSE-PROXY.md). A containerized proxy also needs [compose.proxy.yaml](https://raw.githubusercontent.com/1offdev/talos-cluster-manager/main/compose.proxy.yaml).

**Existing installation** · Keep your edited `.env` when upgrading. See [backups, updates and source builds](OPERATIONS.md) before switching from a native installation. Compose starts with independent state.

## Run locally

Install the .NET SDK pinned in [global.json](global.json). On macOS or Linux, the manager automatically installs and verifies its own [pinned CLI versions](OPERATIONS.md#managed-cli-versions) on first launch. Your existing shell tools are unaffected. From the repository root, run the following commands.

```sh
dotnet restore Manager --locked-mode
dotnet run --project Manager --urls http://localhost:5080
```

Open [the local dashboard](http://localhost:5080/) and, on first run only, read the one-time setup token on the machine running the manager.

```sh
cat ~/.local/share/talos-manager/setup-token
```

Create an administrator, then open **vCenter settings → [Prepare vCenter, export scripts or verify access](ACCESS-AND-CONFIGURATION.md#prepare-vcenter)**. Use guided setup or [export a govc or PowerCLI script](ACCESS-AND-CONFIGURATION.md#run-setup-independently) with read-only inventory access. A vCenter administrator can review and run the script on a trusted workstation. If you already have a limited account, verify its placement privileges or enter it directly in vCenter settings. The network must provide DHCP and a reserved Kubernetes VIP outside the DHCP pool.

Keep the dashboard on loopback. The data directory and encryption keys must stay private and outside the repository. See [operation and verification](FINAL-REPORT.md) for backups, teardown risks and limitations.

## Manage your installation

- **Logs** streams manager events and provides a sanitized support bundle. See [troubleshooting and log access without signing in](LOGS.md).
- **Backups** configures [Litestream to S3 and full server recovery](BACKUPS.md). Export the encrypted recovery kit before an incident.
- **Users** assigns [per-cluster actions and optional OIDC identities](ACCESS-AND-CONFIGURATION.md). This guide also covers YAML templates, cloning and machine configuration.
- **Add vCenter** saves another encrypted connection. Choose the destination from **Clusters** before creating or recovering a cluster. All endpoints share the VIP pool and cluster names. Existing jobs keep their original connection.
- **[Software sources](OPERATIONS.md#software-sources-and-cache)** checks downloads, verifies manual uploads and previews cache transfers between local storage and S3.
- **GitOps** lets administrators review Flux and Argo CD across clusters, preview sync resources and copy CLI checks.
- **Deployment details** offers [maintenance and worker changes](MAINTENANCE.md), [background monitoring and alerts](MONITORING.md) and [optional integrations and GitOps bootstrap](INTEGRATIONS.md). Flux and Argo CD reconcile directly from Git even when the manager is offline.

The quick install uses [`v0.1.0-preview.21`](https://github.com/1offdev/talos-cluster-manager/releases/tag/v0.1.0-preview.21). The [administrator terminal](OPERATIONS.md#browser-terminal) supports tabs, split views and read-only queries. The console groups **Infrastructure** and **Administration** in a sidebar, with a menu on smaller screens. Other additions include the [audit log](AUDIT.md), [local groups and OpenID Connect mappings](ACCESS-AND-CONFIGURATION.md), expiring grants, member passkeys, [fleet health](MONITORING.md), restore inspections and [software update checks](OPERATIONS.md#release-comparison).

### Offline guidance

Open [Ask TCM](ASK-TCM.md) in the header to ask a question or browse the guide. Choose **Explain item** for instant help or **Select & ask** to ask about a specific control without activating it. Help stays open across pages and tabs in the same signed-in session. The guide works without downloads. Administrators can enable optional local IBM Granite 350M from the same panel for question matching and passage highlighting.

### Cluster security and automation

Use [Security](SECURITY-REVIEW.md) to check a managed cluster and review [optional security tools](SECURITY-INTEGRATIONS.md). [Export integrations to Git](GITOPS-ADOPTION.md) for reuse with Flux or Argo CD. [GitHub Actions runner scale sets](RUNNERS.md) support GitHub.com and GitHub Enterprise Server. [Cilium and Hubble Relay](CILIUM.md) are available for new lab clusters.

## Administrator security

Open **My security** for your own credentials and sessions. Configure the provider under **Administration → Single sign-on**. The current local administrator password confirms changes and remains available for recovery. Both additional sign-in methods are optional.

- [Register a passkey](PASSKEYS.md) using localhost or the configured HTTPS origin. Return to the same hostname for sign-in.
- For single sign-on, register a confidential OpenID Connect client with the redirect URI shown in the app. Enable OAuth 2.0 authorization code flow with PKCE and the `openid` scope. Enter the exact HTTPS issuer, client ID, client secret and optionally **one administrator’s subject** from the provider’s `sub` claim for that client. Verify the subject with your identity administrator. Anyone matching this identity has full administrator rights.
- Preapprove each member under [Users](ACCESS-AND-CONFIGURATION.md#accounts). Choose **SSO only** to keep passwords at the provider. A group claim alone never admits a new user.
- Use **Test SSO connection** to verify discovery and signing keys with system trust or a private CA. See the [Keycloak checklist](LOGS.md#keycloak-and-openid-connect). Test the full login in a private window. Updating or disabling SSO invalidates existing SSO sessions. The secret is encrypted at rest and must be supplied again on update. For a SAML-only directory, use an identity broker that exposes OpenID Connect. Direct SAML is unsupported.

## Cluster layout

The default has three control planes and two workers. **Advanced settings** also offers Development (one of each), Sandbox (one combined node) and Compact (three combined nodes). A single control plane loses API access during reboots. Combined nodes share resources with workloads.

Add named worker groups for application, database, storage, gateway, monitoring or GitHub Actions Runner Controller (ARC) workloads. Up to 12 groups and 25 total VMs are supported. Each group can override CPU, memory, OS disk, pool, datastore, network and existing VM folder. All selected networks need DHCP and node-to-node connectivity. Save reusable layouts as [environment profiles](ENVIRONMENTS.md).

After deployment, open **Maintenance** to [resize worker groups or change control-plane membership](MAINTENANCE.md). The local administrator can enable [automatic scale-out](AUTOSCALING.md) per worker group. Removing VMs always requires confirmation.

Worker labels and taints apply in Kubernetes. Select nodes with a label such as `workload=runner` and add a matching toleration for a tainted group. ARC needs a separate installation and scales runner pods within available capacity. Use a dedicated cluster for untrusted builds. Storage groups need separate durable storage. Use pod anti-affinity for replicas.

Optional mandatory DRS anti-affinity separates control planes or members of a worker group across ESXi hosts. It needs DRS and cluster-wide `Host.Inventory.EditCluster` authority. Leave it off for a tightly scoped account. Insufficient surviving hosts can prevent power-on. [Teardown](OPERATIONS.md#drs-rule-cleanup) removes verified TCM-created rules before deleting VMs. Rules without confirmed ownership require manual review.

## Example placement

In **VMs and Templates**, create the parent folders. In **Hosts and Clusters**, choose or create the resource pools separately. For a cluster named `demo-cluster`, leave **Cluster VM folder** blank to use that name.

| Environment | Parent VM folder | Resource pool |
|---|---|---|
| Development | Talos Managed / Development | Talos-Dev |
| Test | Talos Managed / Test | Talos-Test |
| Production | Talos Managed / Production | Talos-Prod |

The manager creates the cluster subfolder if missing. Save placement and sizes as an [environment profile](ENVIRONMENTS.md). To create a child pool, name it and confirm at review. Teardown retains folders and pools.

Under **Advanced settings**, select verified versions and add searchable labels such as `env=dev, team=platform`. Labels are local metadata. Keep secrets out of names and labels.

## VIP pool and live status

Open **VIP pool** or **Manage VIP pool** on the creation form. Paste approved IPv4 addresses from your network team, separated by commas or new lines. The list starts empty, including after an upgrade. Existing cluster VIPs and recorded node addresses block matching entries. Successful Kubernetes checks also report node IPs, including DHCP changes. No discovered address becomes approved automatically.

Choose an available VIP on the selected network. The list covers the manager installation as a whole. It cannot verify DHCP reservations, subnet membership, or external use. Paused and cancelled deployments keep their VIP. Successful teardown returns an approved VIP to the pool unless another recorded use blocks it. Confirm removal of unused entries when approval expires.

**Advanced settings** can reserve two additional, distinct addresses for an application Gateway and an F5 virtual server. These are optional records. Configure networking separately. Teardown releases local reservations even if an external system still uses the address.

Use **Clusters** and **Machines** to search deployments, inspect readiness and copy vCenter VM IDs. While the dashboard is open, it checks deployment records every 2–5 seconds and samples completed clusters about every 15 seconds using read-only Kubernetes API requests. Hover, focus or tap the question marks for field guidance.

**Deployment details** shows CPU and memory use when the Kubernetes Metrics API reports all expected nodes. The manager checks vCenter about once per minute while the dashboard is open. Machines shows the last known IP and MAC. Activity records changes observed during polling.

Open [Cluster health](MONITORING.md) for live etcd and service checks, machine details, ESXi placement, workloads, events, client certificate expiry and vCenter resource trends. Background monitoring keeps sampling completed clusters while the manager runs.

## Backups and recovery

Enable [streaming and export a recovery kit](BACKUPS.md). Also back up the database and key directory while stopped. Fresh macOS installations also need their Keychain entries. Existing installations keep file keys until you [opt into migration](Manager/Security/KEYCHAIN.md). Save each downloaded talosconfig separately in secure storage.

Use **Recovery** to search a VM folder and all visible subfolders with vCenter access alone. Discovery recognizes manager-marked VMs. All groups must be visible within this search scope for import. The original VM count can differ after scaling. Import requires a running cluster whose current Kubernetes membership matches the discovered machines. To restore monitoring from scratch, select the matching group, upload the original single-cluster talosconfig and review the API VIP detected from Talos. Successful import registers that address as in use, even with an empty VIP pool. A conflicting reservation blocks import. The manager verifies all expected VMs, etcd membership, Talos health and Kubernetes readiness before saving downloads. Imported clusters have no teardown action. For a cluster already in the manager, select **Open deployment**. **Repair downloads** appears only when a completed deployment matches the VM and disk identities and a download is missing or unreadable. It cannot reconstruct the original machine secrets or lost history.

See [cluster maintenance](MAINTENANCE.md) for scheduling, Kubernetes patches, client credential rotation, node actions and worker changes. See [etcd disaster recovery](ETCD-RECOVERY.md) for protected snapshot downloads and operator recovery steps.

## Rolling Talos upgrades

**Check Talos versions** compares live node versions with the saved deployment and identifies the next patch offered by this TCM build. **No further patch in TCM** means the configured upgrade path ends here. Newer upstream versions may exist. The separate Kubernetes link opens **Maintenance** with the patch operation selected for review.

Each node pulls a VMware installer container image from Image Factory during its upgrade. An OVA upload applies only to VM creation. For a restricted network, expand **Installer download and restricted networks** for the exact installer reference and a copyable command to create a local OCI cache. Configure a trusted registry mirror separately before relying on that cache.

Administrators can watch the [native Talos dashboard](OPERATIONS.md#talos-dashboard) during deployment and upgrades. [Rolling rollback](ROLLBACK.md) requires evidence from a managed upgrade and matching live boot identities. Talos can only confirm availability of the previous boot entry at execution time.

Open **Deployment details → Talos OS → Check Talos versions**. Manager-created clusters support v1.14.6 → v1.14.7 → v1.14.8, one reviewed patch at a time. The manager verifies running versions and retains the VMware guest agent through the same Image Factory schematic. Kubernetes stays at its current version.

1. Schedule maintenance. Check spare capacity, PodDisruptionBudgets, storage quorum and access from the nodes to Image Factory. Single-replica services can experience outages.
2. Make and verify an etcd snapshot and separate workload backups. The checkbox records your confirmation. Upgrade submission does not automatically take a backup.
3. Review the node order, confirm backups, type the cluster name and choose **Start rolling upgrade**. The background worker handles one control plane at a time, then one worker at a time. It checks VM identity, versions, Talos health, etcd, the API VIP and all expected nodes before advancing.
4. **Stop upgrade** prevents further commands. An in-flight operation can still finish. An interrupted worker pauses for review. If no command was issued, you can cancel the unstarted upgrade.
5. For a pending node, inspect its running version, staged image, reboot and cordon state. Resolve disruption budgets or failed drains. If it still reports the old version, establish the outcome and finish that node manually using the [Talos upgrade guide](https://docs.siderolabs.com/talos/v1.14/configure-your-talos-cluster/lifecycle-management/upgrading-talos). The manager requires the pending node at the target version and will never replay its upgrade. Check versions again, confirm and select **Resume rolling upgrade**.

## Development

Run `dotnet run --project Checks` for isolated checks. The optional Linux integration test `./VmwareChecks/run.sh` uses a temporary loopback vSphere simulator. See [Talos image verification](Manager/Talos/VERIFICATION.md) for the pinned image and tooling.

Before sharing changes, run `python3 Checks/privacy.py` and review the actual staged diff. Use reserved example domains and documentation IP ranges in examples. Share only reviewed Git content. The working directory can contain ignored private files and build artifacts.

## License

Original project code is available under [0BSD](LICENSE). The bundled [Heroicons](Manager/wwwroot/Heroicons.LICENSE.txt) and [Inter](Manager/wwwroot/Inter.LICENSE.txt) retain their MIT and SIL Open Font licenses respectively. See [third-party notices and source links](THIRD-PARTY.md) for the bundled tools and dependencies.
