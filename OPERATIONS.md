# Running Talos Cluster Manager

## Find the setup token in Docker

If the setup page opens but Compose reports `service "manager" is not running`, your deployment tool may have started the manager under a different project name. Use a private terminal on the Docker host. Keep the existing deployment running.

1. List the running containers and identify the manager by its image. If several match, confirm which deployment serves the setup page.

```sh
docker ps --format "{{.ID}}  {{.Names}}  {{.Image}}"
```

2. Replace `CONTAINER` with that container’s ID or name. A network alias may differ from its name.

```sh
docker exec CONTAINER cat /state/data/setup-token
```

3. Paste the token into **Set up administrator**. Keep it private. The manager removes the file after setup. If you see **Sign in**, use the existing account.

## Docker Compose

Use Docker Engine with BuildKit and Compose v2 or later on a Linux AMD64 or ARM64 host. Docker Desktop can build the Linux image too. Run these commands in the repository root.

```sh
docker compose config --quiet
docker compose up -d --build --wait
docker compose ps
docker compose exec -T manager cat /state/data/setup-token
```

Open [the dashboard](http://localhost:5080). Read the setup token only on first run in a trusted terminal. It disappears after administrator setup. Sign in with the existing administrator on subsequent starts. Keep the same hostname for passkeys.

The service listens on port 5080 and Compose publishes it only on host loopback. For a remote Docker host, use an authenticated SSH tunnel from your workstation, for example `ssh -N -L 5080:127.0.0.1:5080 operator@manager.example.org`. For a shared HTTPS deployment, follow the [reverse proxy guide](REVERSE-PROXY.md). See [passkeys](PASSKEYS.md) and [SSO](README.md#administrator-security). Never expose the plain HTTP listener on an untrusted network.

A new Compose project starts with its own database and keys. Stop a native instance on port 5080 before switching. Starting Compose does not import a Mac installation or its Keychain. Keep the original installation and backups intact. Never run two managers against the same deployment records.

The image contains the published .NET app and verified tools. The build needs HTTPS access to Microsoft Container Registry, NuGet, GitHub release assets, get.helm.sh and Kubernetes downloads. Runtime needs access to vCenter, ESXi upload endpoints, Image Factory, the cluster API VIP, Talos nodes and any configured identity provider. Check that the Docker network does not overlap infrastructure networks. No Docker socket, privileged mode or host tool mount is required.

The app runs as UID and GID 1654 with a read-only root filesystem, no extra capabilities and temporary storage at `/tmp`. Run one replica. `/healthz` reports whether the server is responding with a verified toolset. It discloses no cluster data. It does not contact vCenter. Compose restart policy handles process exits. See [manager logs and troubleshooting](LOGS.md) for live diagnostics, offline log review, sign-in failures and rotation. To investigate an unhealthy service, run the following commands.

```sh
docker compose logs --tail 60 manager
docker compose exec -T manager dotnet Manager.dll --check-tools
```

### Restart, updates and backups

Under **Administration → Software updates**, enable **Notify administrators about new TCM images** for a daily check of the published quick-install image, including previews. This opt-in setting lives in the manager data directory. The server reads the public sample environment file from `raw.githubusercontent.com` on enablement, startup and daily thereafter. It never uploads your environment file. Source builds have no release tag to compare.

When a newer image is available, follow the header notification to review the release notes and copy the Compose image setting or Kubernetes image reference. Apply it through your deployment system. The separate **Check GitHub releases** action can show a newer release while its image is still building.

See [Litestream setup and server recovery](BACKUPS.md) for streaming to S3, encrypted kit export and bootstrap from an empty host.

```sh
docker compose restart manager
docker compose up -d --wait
```

For an update, finish or pause deployments, back up the stopped service, then run `docker compose up -d --build --wait` with the reviewed source. The default tag is local. For published releases, pin a reviewed registry digest in your deployment.

| Compose volume | Mount | Retention |
|---|---|---|
| data | `/state/data` | SQLite, setup state, job history and protected credentials. Back up the entire stopped volume. |
| keys | `/state/keys` | ASP.NET Data Protection key ring. Back up separately with restricted access. |
| cache | `/state/.cache` | Verified software downloads and installed optional clients. Rebuildable from approved sources. |

Use `docker compose stop manager` before taking a consistent backup. The default project name is `talos-manager`. Keep the same project name to reuse its named volumes. Encrypt backups and storage at rest. Linux file keys are access controlled and are not independently encrypted by the manager. Losing the key ring can make protected credentials and downloads unreadable. Restore the matching data and key volumes with their original ownership and restrictive permissions before starting. Verify sign-in and configuration downloads in isolation before reconnecting infrastructure. Avoid volume deletion during upgrades.

## Software sources and cache

Open **Administration → Software sources** as the local administrator. **Check sources** requests the first byte of each approved file from the configured mirror or official host. Optional weekly checks begin shortly after startup. **Fetch and cache** and manual uploads verify the full file against the release SHA-256 pins. A catalog entry does not indicate installation.

Under **Source settings**, set a local limit (default 4 GiB) and optionally configure an HTTPS mirror with files named by lowercase SHA-256. The manager uses verified local files, then configured S3 objects, then the mirror and finally official downloads unless mirror-only mode is enabled. S3 authorization or integrity errors stop retrieval. Missing objects allow fallback. A failed upload to S3 leaves the verified local file available.

These settings cover VMware OVAs, integration releases, optional terminal clients and catalog fetches. Required tools bundled with the container or installed during native startup have independent verification. Release metadata and container images pulled by cluster nodes use separate endpoints.

### Move the cache to S3 or back

1. Use a dedicated bucket or prefix separate from backups. Allow GetObject and PutObject under `<prefix>/artifacts/`. AWS may require ListBucket permission to distinguish missing keys from access denial. The manager never deletes S3 objects. Set retention on the provider.
2. Enter the bucket, region and credentials. For a custom HTTPS endpoint, a blank signing region defaults to `us-east-1`. Enable path-style addressing when required. Test access and save. The test overwrites a small probe under `<prefix>/artifacts/probe`. Settings are protected in the data volume. After a database-only recovery, reconfigure them.
3. Choose **Migrate cache → Preview move to S3**. Confirm the files. The manager reads each S3 copy back and checks its digest before removing the corresponding local file. Installed binaries and files outside the approved catalog remain local. Operations may fetch files locally again.
4. Before removing a provider, choose **Preview local copy**. Review the individual sizes, total, additional bytes and projected usage. Remote statistics cover current catalog keys only. Local usage includes other files in the cache directory. Existing verified files need no extra space. The manager blocks restores exceeding the limit or leaving less than 1 GiB available on the cache volume. Free space is a point-in-time estimate. Other processes can consume it.
5. Confirm and wait for verification before disconnecting S3 in **Source settings**. You can leave the page while a transfer runs. If interrupted, preview again to account for completed files. A transfer can stop partway through. Neither direction changes existing deployments.

The weekly and pre-publication GitHub workflows download and verify the full catalog. To run the same check from the repository root with the pinned SDK, allow several GiB of downloads.

```bash
dotnet run --project Checks -c Release -- --check-sources
```

## Recover a paused VMware image download

The manager downloads a pinned VMware amd64 OVA for the selected Talos version. Allow outbound HTTPS to both `factory.talos.dev` and `assets.factory.talos.dev`. A 404 at the asset host’s root is inconclusive. The actual request follows a signed redirect. Check the manager host or container’s clock, DNS, proxy and trusted CA store. The vCenter CA setting applies only to vCenter.

1. As the original administrator, open **Deployment details** for the job paused at **Verifying VMware OVA**.
2. Choose **Download matching OVA** or copy its URL to another trusted computer. The link includes the required **`siderolabs/vmtoolsd-guest-agent`** extension so vCenter can report DHCP addresses before bootstrap. If using the Image Factory wizard, select the job’s exact Talos version, VMware amd64 and only that extension. Leave other customizations unchanged.
3. Select the downloaded file and choose **Verify and cache**. Keep the tab open until SHA-256 verification completes. The manager checks the exact size and a reviewed digest before publishing the file to its persistent cache. A mismatch leaves the cache unchanged. A new Factory build may require review even if the version is identical.
4. Choose **Retry deployment** when ready, or resume the paused worker operation under **Maintenance**. Uploading alone never starts a deployment. The worker verifies the cache again. Nodes still need network access to installer and container registries.

If an HTTP proxy rejects the upload with 413, allow a 256 MiB request body for the manager’s `/images/{id}/ova` POST route. The manager restricts each upload to the selected release’s exact length. Allow at least 242 MiB of cache capacity plus the 1 GiB disk reserve.

## Hosting on Kubernetes

The image can be run as a single Linux pod. This deployment model has not been validated on a live cluster. Prefer a separate management cluster or external host. A manager hosted on a cluster it manages can go offline during a drain, network outage or teardown. Move management off that cluster before disruptive maintenance or teardown. Keep independent, protected copies of the kubeconfig, talosconfig and recovery kit outside the hosting cluster.

Use a single replica with a Recreate strategy and storage that supports SQLite locking, such as a single-writer block volume with a local filesystem. Prevent overlapping processes when rescheduling. Mount the same persistent data and key paths listed above with ownership for UID 1654. Provide writable cache and temporary space, allow at least 60 seconds for shutdown, disable service account token automount and drop all capabilities. Expose port 5080 privately, probe /healthz and use a [trusted HTTPS proxy](REVERSE-PROXY.md) with WebSocket support and a stable origin. Keep the required outbound routes available from the pod.

For a deployment named manager in the current namespace, operators with pod log access can follow recent output.

```sh
kubectl logs deployment/manager --since=30m --follow
```

## GitHub Container Registry

The [release workflow](.github/workflows/publish-image.yml) runs on publication of a GitHub Release in a public repository. Ordinary commits, pushes, tags without a release and draft releases do not publish an image. Choose a release tag like `v0.1.0` or `v0.1.0-preview.1`. The workflow checks the source and approved toolset, builds on native Linux AMD64 and ARM64 runners, and publishes a multi-platform tag at `ghcr.io/<owner>/<repository>:<release-tag>` in lowercase owner and repository names. The registry credentials come from the job-scoped GitHub token. The image includes repository and revision labels, a software bill of materials and build provenance.

**First release** · Enable Actions and allow package writes for the publishing jobs. GitHub [defaults new packages to private](https://docs.github.com/en/packages/learn-github-packages/configuring-a-packages-access-control-and-visibility). In the owner’s **Packages**, open the container, select **Package settings → Change visibility → Public** and confirm. GitHub treats this change as irreversible. The last workflow job inspects both architectures and attempts a pull without credentials. If it ran before the visibility change, rerun the failed job. Check package linkage and the release tag before announcing availability.

Once a release is public, set the image reference for Compose. Replace the example owner, repository and tag with the published values. For production, use `ghcr.io/<owner>/<repository>@sha256:<index-digest>` to pin an exact build.

```sh
export TALOS_MANAGER_IMAGE=ghcr.io/example-org/talos-cluster-manager:v0.1.0
docker compose up -d --no-build --pull always --wait
```

Use the same image reference for later Compose commands. Unset `TALOS_MANAGER_IMAGE` before returning to a source build. The service uses the same volumes when the project name is unchanged. Back up data and keys before switching releases.

## Integration downloads

For GitHub Releases, allow the manager outbound HTTPS to `github.com` and `release-assets.githubusercontent.com`. Some catalog entries use `raw.githubusercontent.com` or `codeload.github.com` directly. TCM verifies the pinned SHA-256 before creating cluster resources. A release download failure leaves that attempt safe to retry after connectivity is restored. For failures after installation started, inspect existing resources first.

## Talos verification after reboot

When a node has a pending Talos upgrade, the manager retries unavailable version, Image Factory schematic and boot ID reads up to six times. It also waits for vCenter to report a unique guest address for the rebooting VM. The same retry budget covers all these checks. Delays start at three seconds and increase to thirty seconds. The activity message identifies the affected VM and retry. Each attempt refreshes VM identities and addresses. No upgrade command is retried. Post-reboot verification has a 25-minute limit per node per attempt, including the native health check. The manager compares the boot ID before and after cluster health checks. A confirmed schematic mismatch, unexpected version, VM identity change or additional reboot pauses the job. Inspect VM events and boot history if a second reboot invalidates a saved checkpoint. Resuming cannot override a conflicting boot record.

If paused, use **Talos OS → Check Talos versions** and inspect the pending VM. Version checks alone do not complete the rollout. When the running versions match and the node is healthy, **Resume rolling upgrade** verifies the pending node before continuing. On the final node only verification remains.

## Kubernetes upgrade progress

Under **Deployment details → Maintenance**, select the Kubernetes patch and run the readiness check. After confirmation the manager performs a dry run, then tracks image preparation, control-plane components, kube-proxy configuration, kubelets and manifests. The **Activity** menu shows the latest step and links back to the job. Closing the browser leaves the upgrade running.

Counts show explicit node confirmations for the current component. The proxy configuration step has no per-node completion message. The last report can remain unchanged while Talos waits for a pod or a restart. If the CLI output format changes, progress details can be incomplete. The manager checks health, readiness and component versions separately before recording the new Kubernetes version. A paused job retains its last report. Review actual cluster state before resuming.

## Talos dashboard

Open **Deployment details → Talos dashboard** after the manager has a Talos configuration and node addresses. The original administrator and cluster administrators can view up to six nodes per page. Use **F1 Summary** for boot stage, addresses, readiness and console messages, **F2 Monitor** for metrics and processes, and **F3 Resources** for resource types. Choose one node or all nodes on the page, then select **Start dashboards**. Stop the dashboards to change the selection. Use the arrows for individual lines, **PgUp** and **PgDn** for pages, and **Home** for the beginning. **Follow tail** resumes live log scrolling in Summary. In Monitor and Resources, **End** jumps to the bottom. With the console focused, the corresponding keyboard keys work too, including End for Follow tail. Opening resource details is disabled because they can expose sensitive YAML. Switch a single panel or use **All nodes on this page**. Switching screens reuses each running dashboard client. **Expand** shows one screen at full size. Scroll horizontally on small displays.

Each visible group runs one read-only `talosctl dashboard` client per node, including when a single node is expanded. The manager contacts the recorded IPs on TCP 50000. Client refresh is requested every three seconds. A connected stream reports transport health only. Check the last screen update and node messages for API failures. Only nine fixed navigation keys are allowed. The browser cannot send arbitrary keystrokes or commands. Console output may contain sensitive information. The manager audits opening the view without recording screen contents.

Use **Stop dashboards** to release the clients. Leaving the view, loss of authorization, disconnection or a one-hour session limit also stops them. Background browser tabs can remain connected. At most three groups can run concurrently per manager. Use Fleet health for unattended monitoring. Allow streaming HTTP responses without proxy buffering on `/terminal/dashboard/`. Native Linux hosts need `/usr/bin/script` (bsdutils on Debian), `/bin/stty` and a working pseudo-terminal filesystem.

## Browser terminal

The original administrator and [cluster administrators](ACCESS-AND-CONFIGURATION.md#cluster-administrators) can open **Terminal**. Select a target per tab. Use **Help** for the supported commands on that target. CLI help may describe additional operations that the terminal blocks.

- **Local tools** provides help and version checks, including Litestream. Backup actions stay in Backups.
- **Cluster** uses its own temporary kubeconfig for kubectl and Helm, talosconfig for Talos and the saved vCenter connection for govc. Talos commands target active nodes with known addresses. etcd queries target control planes.
- **vCenter** uses saved credentials with certificate verification for inventory queries. Choose a saved endpoint directly even before deploying.
- **GitOps → Inspect with the CLI** opens a terminal in a new tab with the cluster selected. Paste the inspection command and press Enter. The read-only kubectl queries work with the cluster kubeconfig and accept the namespace flag before or after the verb.
- **Flux and Argo CD clients** require the manager's installation record for that cluster. The first matching command downloads Flux 2.10.2 or Argo CD 3.6.6 from GitHub Releases. The executable is checked against its SHA-256 pin before use. Allow HTTPS to GitHub release assets and execution from the manager account's cache directory. Argo CD uses core mode and the argocd namespace. External controller installations are not automatically detected.

**Hide sidebar** frees horizontal space on desktop. **Expand** fills the window and Escape restores the previous layout. **Wrap lines** reflows long output in every pane without changing copied text. Leave it off for wide tables. The browser remembers the sidebar and wrapping preferences.

Try a live query on a selected cluster. Press Ctrl+C to stop.

```sh
kubectl get pods -A -w
```

Use **+** for up to eight tabs, or choose side-by-side, stacked or four panes. Layout changes keep commands running. Alt+1 through Alt+8 switches tabs. Use arrow keys for history and Tab for completion. Copy selected text normally or use Copy for a pane. Paste a single line and press Enter to run. Clipboard buttons may require HTTPS or localhost. Keep commands free of credentials.

Only approved read operations run. Shell scripts, plugins, arbitrary flags and full-screen interactive programs are unavailable. Each command has a five-minute and four-million-character limit. The manager allows eight concurrent commands in total. Leave response streaming enabled at the reverse proxy. A browser disconnect stops the command when detected. History and bounded scrollback live in page memory and disappear on reload. The audit log records the actor, approved operation and applicable cluster ID without raw input or output.

## Managed CLI versions

Under **Edit vCenter → Manager tools** the administrator can see the required versions and startup checks. The private toolset is independent of Homebrew and shell PATH. The app does not install anything on the managed cluster for tool management.

| CLI | Approved version | Compatibility checks |
|---|---|---|
| litestream | 0.5.20 | S3 streaming, snapshot, sync, integrity and cold restore |
| helm | 4.3.3 | Pinned chart rendering and install commands |
| govc | 0.56.2 | Loopback vSphere simulator, certificate trust, placement, OVA import, DRS, teardown |
| talosctl | 1.14.8 | Machine configuration generation and cloud validation, scheduling, upgrade and rollback flags |
| kubectl | 1.37.1 | Local kubeconfig parsing, HTTPS probes, drain and readiness flags |

The embedded [tool manifest](Manager/tools.lock.json) pins Linux and macOS binaries for AMD64 and ARM64. The [govc release](https://github.com/vmware/govmomi/releases/tag/v0.56.2) archive and extracted executable both have SHA-256 pins. Talos uses the [official release digest](https://github.com/siderolabs/talos/releases/tag/v1.14.8). Kubernetes publishes a `kubectl.sha256` alongside each [binary](https://dl.k8s.io/release/v1.37.1/bin/linux/amd64/kubectl.sha256).

Native startup installs missing files under `~/.local/share/talos-manager-tools/<platform>/<versions>`. Allow time for the first download. Each verified file is moved into place atomically. Set `TALOS_MANAGER_TOOLS` to an absolute private parent directory to change the location. For offline use, prepare the directory on a trusted machine with the same OS and architecture and copy the versioned directories with executable permissions intact. The image installs during build and never downloads replacement CLIs at runtime.

```sh
dotnet run --project Manager -- --ensure-tools
dotnet run --project Manager -- --check-tools
```

The first command downloads missing binaries. The second checks the existing files offline. Each startup verifies SHA-256 and reported versions before enabling deployment processing. Before each command, the manager checks the file's size, last-write timestamp and symlink status. These checks detect accidental replacement. Restrict write access to the installation directory. If verification fails, the app keeps local access available, displays a warning and blocks CLI execution. Stop the native manager and run `dotnet run --project Manager -- --install-tools` to replace the private toolset, then restart. For containers rebuild or restore the trusted image.

### Testing upstream changes

Open **GitHub → Actions → Manager compatibility → Run workflow** to check upstream versions on demand. The [workflow](.github/workflows/cli-compatibility.yml) also runs Mondays at 06:17 UTC. Choose one required CLI to isolate a change, or **all** to try the complete set. Pull requests test pinned tools and Compose startup. Scheduled and manual runs add the following checks.

- One job resolves the stable versions and SHA-256 digests into a single proposal. Each runner independently checks those exact releases against official metadata and rejects downgrades, changes to existing pins or any digest mismatch.
- Linux AMD64, Linux ARM64 and macOS exercise the five required CLIs with temporary candidate pins. Litestream must restore a snapshot and a later write with SQLite integrity intact. Linux includes the vSphere simulator. Linux AMD64 also runs browser-based backup and cold recovery against an isolated HTTPS S3 service.
- The Linux AMD64 candidate job also checks every pinned catalog installer with the proposed tools. A separate job checks upstream integration releases. It verifies downloads and renders the installer configuration using pinned Helm or reads the supplied manifests directly. It checks the resources used by health probes and flags unexpected NodePort or LoadBalancer services for Argo CD and monitoring. No manifests are applied.

After all CLI runners pass, download **tested-cli-proposal** from the run. Compare its `tools.lock.json` SHA-256 with the job summaries and review the diff against `Manager/tools.lock.json`. The artifact covers the CLI checks only. The separate upstream integration and source jobs report their own results. A missing digest, changed download location or unavailable feed can block testing. Review those failures before concluding that an update is incompatible. The optional Flux and Argo CD terminal clients retain their reviewed pins.

For local checks, use a disposable environment without production credentials, the pinned SDK, Python 3.11+, curl and OpenSSL. The commands below test pinned tools, candidate tools and integration releases respectively.

```sh
python3 Checks/cli_compatibility.py
python3 Checks/cli_compatibility.py --latest
dotnet run --project Checks -c Release -- --check-integrations
```

For the additional Linux recovery test, install Chrome or Chromium with its matching ChromeDriver on PATH and run the following from a temporary Python virtual environment.

```sh
python -m pip install 'selenium==4.55.0' 'moto[server]==5.2.7'
python Checks/cli_compatibility.py --latest --s3
```

To replay one proposed change in a clean checkout, run the following in Bash. The first command writes a new file outside the checkout. The second checks it against the same base pins, then runs the tools in a disposable copy.

```bash
proposal="$(mktemp -d)/tools.lock.json" &&
python3 Checks/cli_compatibility.py --tool Litestream --resolve "$proposal" &&
python3 Checks/cli_compatibility.py --tool Litestream --candidate "$proposal" --catalog
```

**Changing the shipped tools requires a release.** Passing checks leave all pins unchanged. A maintainer must review the proposed lock file, dependency licenses and notices before updating the lock and the corresponding review hashes in `Checks/licenses.json`. The publication workflow checks the pinned toolset, license evidence and catalog workloads before building images. Review release notes and digests, verify the change on a non-production cluster, and update the relevant pins and documentation in a reviewed manager release. CLI updates and cluster OS or Kubernetes upgrades are separate decisions.

## Release comparison

Open **Administration → Software updates** to review three distinct inventories.

- **Manager** shows the running build. Packaged releases compare against the latest release including previews. Source builds display their Git revision when available and have no comparable release tag.
- **Installed tools** shows the required CLIs and any cached optional clients for this build. Required tools undergo startup version and digest checks. The page checks file metadata against that verification and hashes cached GitOps clients without downloading or executing them. An unverified file has no trusted installed version. The pinned version is the exact release TCM expects. Upgrade TCM to receive a different toolset.
- **Integration catalog** shows installer versions offered by this TCM build. A catalog entry does not certify compatibility with your cluster. Expand a count to see the cluster names and versions recorded at installation. Only successful installations on clusters that have not been destroyed count. Changes made outside the manager can differ from those records. The comparison uses the catalog version, which can differ from an installed version.

Choose **Check GitHub releases** for a read-only comparison. No account, cluster or installed version data is sent. The manager fetches fixed public endpoints and caches release metadata in memory for 15 minutes. It checks stable CLI releases, searches up to 100 recent releases per integration repository and reads the F5 chart directory. Missing matches, timeouts and rate limits can leave versions unavailable. Product links open the matched release when possible.

**Newer upstream** means the publisher has released a newer version. Checking releases never changes installed software. A successful manifest check confirms that the installer can prepare the expected resources with test inputs. Live admission policies, storage, permissions and controller readiness require checks on the target cluster.

The CLI candidate check includes govc, talosctl, kubectl, Helm and Litestream. It verifies archive and executable digests and exercises command interfaces on an isolated runner. Helm and Litestream checks include the flags used for installation, replication, retention and recovery. Run the separate [backup exercise](BACKUPS.md) before promoting a Litestream change. All five versions now participate in the tool directory name. Existing verified native binaries are copied from the older directory when possible. Preserve the prior directory for rollback.

## DRS rule cleanup

1. Open **Deployment details → Teardown → Review teardown**. Check the listed DRS rules and VMs. TCM records the compute cluster, rule key, UUID and VM IDs after a successful create and verification. Older deployments and rules discovered after an interrupted creation can lack this record. Review those rules manually in vCenter under **Cluster → Configure → VM/Host Rules**.
2. Ensure the connection has `Host.Inventory.EditCluster` on that compute cluster if a recorded rule remains. If you switched back to a restricted account, a VMware administrator can remove the verified rule manually before teardown. Keep the existing VM and inventory read permissions. Avoid concurrent rule edits because govc resolves the rule by name at submission.
3. Teardown checks the VMs and rule identities, mandatory anti-affinity settings and exact membership before removing rules. It verifies absence before deleting VMs. If cleanup pauses, inspect **Recent Tasks** and **VM/Host Rules**. TCM does not repeat a pending rule deletion. Resolve any outstanding task and verify the original rule before manual removal, then confirm teardown again.

A stop or failure after rule removal can leave running VMs without host separation. Check placement immediately if teardown is interrupted. TCM never automatically restores removed rules.
