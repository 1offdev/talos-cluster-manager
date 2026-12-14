# Talos Cluster Manager

Create and manage Talos Kubernetes clusters on VMware vCenter from a self-hosted Blazor application. The manager uses a background worker and SQLite to retain progress across browser sessions and restarts.

**Development status** · Work in progress. Test against disposable infrastructure before production use. See [known limitations and verification results](FINAL-REPORT.md). This is an independent project.

## Docker Compose

Run `docker compose up -d --build --wait` in the repository root. On first run, read the setup token with `docker compose exec -T manager cat /state/data/setup-token`. Open [localhost:5080](http://localhost:5080). The image bundles the approved tools. Compose uses separate persistent data and protection key volumes.

For HTTPS behind Traefik, Nginx or Nginx Proxy Manager, see the [reverse proxy guide](REVERSE-PROXY.md) and [Compose override](compose.proxy.yaml).

For prebuilt images, see [GitHub Container Registry releases](OPERATIONS.md#github-container-registry).

See [deployment, backups and CLI compatibility](OPERATIONS.md) before switching from a native installation. Compose starts with independent state.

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

Create an administrator, then open **Set up a limited vCenter account** in vCenter settings. Enter your HTTPS endpoint and credentials in the app. Use a dedicated VM parent folder. The network must provide DHCP and a reserved Kubernetes VIP outside the DHCP pool.

Keep the dashboard on loopback. The data directory and encryption keys must stay private and outside the repository. See [operation and verification](FINAL-REPORT.md) for backups, teardown risks and limitations.

## Administrator security

Open **Security** after signing in. The current local administrator password confirms changes and remains available for recovery. Both additional sign-in methods are optional.

- [Register a passkey](PASSKEYS.md) using localhost or the configured HTTPS origin. Return to the same hostname for sign-in.
- For single sign-on, register a confidential OpenID Connect client with the redirect URI shown in the app. Enable OAuth 2.0 authorization code flow with PKCE and the `openid` scope. Enter the exact HTTPS issuer, client ID, client secret and **one administrator’s subject** from the provider’s `sub` claim for that client. Verify the subject with your identity administrator. Anyone matching this identity has full administrator rights.
- Test in a private window. Updating or disabling SSO invalidates existing SSO sessions. The secret is encrypted at rest and must be supplied again on update. For a SAML-only directory, use an identity broker that exposes OpenID Connect. Direct SAML is unsupported.

## Cluster layout

The default has three control planes and two workers. **Advanced settings** also offers Development (one of each), Sandbox (one combined node) and Compact (three combined nodes). A single control plane loses API access during reboots. Combined nodes share resources with workloads.

Add named worker groups for application, database, storage, gateway, monitoring or GitHub Actions Runner Controller (ARC) workloads. Up to 12 groups and 25 total VMs are supported. Each group can override CPU, memory, OS disk, pool, datastore, network and existing VM folder. All selected networks need DHCP and node-to-node connectivity. Save reusable layouts as [environment profiles](ENVIRONMENTS.md).

Worker labels and taints apply in Kubernetes. Select nodes with a label such as `workload=runner` and add a matching toleration for a tainted group. ARC needs a separate installation and scales runner pods within available capacity. Use a dedicated cluster for untrusted builds. Storage groups need separate durable storage. Use pod anti-affinity for replicas.

Optional mandatory DRS anti-affinity separates control planes or members of a worker group across ESXi hosts. It needs DRS and cluster-wide `Host.Inventory.EditCluster` authority. Leave it off for a tightly scoped account. Insufficient surviving hosts can prevent power-on. The manager does not explicitly remove rules during teardown. Review remaining rules in vCenter.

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

Open [Cluster health](MONITORING.md) for live etcd and service checks, machine details, ESXi placement, workloads, events, client certificate expiry and vCenter resource trends. History accumulates while viewed.

## Backups and recovery

Back up the database and key directory while stopped. Fresh macOS installations also need their Keychain entries. Existing installations keep file keys until you [opt into migration](Manager/Security/KEYCHAIN.md). Save each downloaded talosconfig separately in secure storage.

Use **Recovery** to search a VM folder and its direct children with vCenter access alone. Discovery recognizes manager-marked VMs. All groups must be visible within this search scope for import. To restore monitoring from scratch, approve the original API VIP, select the matching group and upload the original single-cluster talosconfig. The manager verifies all expected VMs, etcd membership, Talos health and Kubernetes readiness before saving downloads. Imported clusters have no teardown action. For a cluster already in the manager, select **Open deployment**. **Repair downloads** appears only when a completed deployment matches the VM and disk identities and a download is missing or unreadable. It cannot reconstruct the original machine secrets or lost history.

## Rolling Talos upgrades

**Up to date** compares the recorded version with the newest verified patch bundled here. Check running versions before maintenance. [Rolling rollback](ROLLBACK.md) requires evidence from a managed upgrade and matching live boot identities. Talos can only confirm availability of the previous boot entry at execution time.

Open **Deployment details → Talos OS → Check Talos versions**. The first supported path is v1.14.7 → v1.14.8 for manager-created clusters. The manager verifies running versions and retains the VMware guest agent through the same Image Factory schematic. Kubernetes stays at its current version.

1. Schedule maintenance. Check spare capacity, PodDisruptionBudgets, storage quorum and access from the nodes to Image Factory. Single-replica services can experience outages.
2. Make and verify an etcd snapshot and separate workload backups. The checkbox records your confirmation. The manager does not create backups.
3. Review the node order, confirm backups, type the cluster name and choose **Start rolling upgrade**. The background worker handles one control plane at a time, then one worker at a time. It checks VM identity, versions, Talos health, etcd, the API VIP and all expected nodes before advancing.
4. **Stop upgrade** prevents further commands. An in-flight operation can still finish. An interrupted worker pauses for review. If no command was issued, you can cancel the unstarted upgrade.
5. For a pending node, inspect its running version, staged image, reboot and cordon state. Resolve disruption budgets or failed drains. If it still reports the old version, establish the outcome and finish that node manually using the [Talos upgrade guide](https://docs.siderolabs.com/talos/v1.14/configure-your-talos-cluster/lifecycle-management/upgrading-talos). The manager requires the pending node at the target version and will never replay its upgrade. Check versions again, confirm and select **Resume rolling upgrade**.

## Development

Run `dotnet run --project Checks` for isolated checks. The optional Linux integration test `./VmwareChecks/run.sh` uses a temporary loopback vSphere simulator. See [Talos image verification](Manager/Talos/VERIFICATION.md) for the pinned image and tooling.

Before sharing changes, run `python3 Checks/privacy.py` and review the actual staged diff. Use reserved example domains and documentation IP ranges in examples. Share only reviewed Git content. The working directory can contain ignored private files and build artifacts.

## License

Original project code is available under [0BSD](LICENSE). The bundled [Heroicons](Manager/wwwroot/Heroicons.LICENSE.txt) and [Inter](Manager/wwwroot/Inter.LICENSE.txt) retain their MIT and SIL Open Font licenses respectively. See [third-party notices and source links](THIRD-PARTY.md) for the bundled tools and dependencies.
