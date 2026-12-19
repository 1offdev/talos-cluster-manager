# Running Talos Cluster Manager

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
| cache | `/state/.cache` | Verified OVA cache. Rebuildable from Image Factory. |

Use `docker compose stop manager` before taking a consistent backup. The default project name is `talos-manager`. Keep the same project name to reuse its named volumes. Encrypt backups and storage at rest. Linux file keys are access controlled and are not independently encrypted by the manager. Losing the key ring can make protected credentials and downloads unreadable. Restore the matching data and key volumes with their original ownership and restrictive permissions before starting. Verify sign-in and configuration downloads in isolation before reconnecting infrastructure. Avoid volume deletion during upgrades.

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

Open **GitHub → Actions → Manager compatibility → Run workflow** to check upstream versions on demand. The [workflow](.github/workflows/cli-compatibility.yml) also runs Mondays at 06:17 UTC. Pull requests test the approved tools and Compose startup. Scheduled and manual runs add the following checks.

- Linux AMD64, Linux ARM64 and macOS exercise the five required CLIs with temporary candidate pins. Litestream must restore a snapshot and a later write with SQLite integrity intact. Linux includes the vSphere simulator. Linux AMD64 also runs browser-based backup and cold recovery against an isolated HTTPS S3 service.
- A separate job checks the nine integration feeds used by Software updates. It verifies downloads and renders the installer configuration using approved Helm or reads the supplied manifests directly. It checks the resources used by health probes and flags unexpected NodePort or LoadBalancer services for Argo CD and monitoring. No manifests are applied.

Read the job summaries for versions and results. A missing digest, changed download location or unavailable feed can block testing. Review those failures before concluding that an update is incompatible. The optional Flux and Argo CD terminal clients retain their reviewed pins.

For local checks, use a disposable environment without production credentials, the pinned SDK, Python 3.11+, curl and OpenSSL. The commands below test approved tools, candidate tools and integration releases respectively.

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

**Approval is a release decision.** Passing checks leave all pins unchanged. Review release notes and digests, verify the change on a non-production cluster, and update the relevant pins and documentation in a reviewed manager release. CLI updates and cluster OS or Kubernetes upgrades are separate decisions.

## Release comparison

Open **Administration → Software updates** to review three distinct inventories.

- **Manager** shows the running build. Packaged releases compare against the latest release including previews. Source builds display their Git revision when available and have no comparable release tag.
- **Installed tools** shows the required CLIs and any cached optional clients for this build. Required tools undergo startup version and digest checks. The page checks file metadata against that verification and hashes cached GitOps clients without downloading or executing them. An unverified file has no trusted installed version. The approved column shows the version pinned by this build.
- **Integration catalog** lists supported products and charts. Expand a count to see the cluster names and versions recorded at installation. Only successful installations on clusters that have not been destroyed count. Changes made outside the manager can differ from those records. The comparison uses the approved catalog version.

Choose **Check GitHub releases** for a read-only comparison. No account, cluster or installed version data is sent. The manager fetches fixed public endpoints and caches release metadata in memory for 15 minutes. It checks stable CLI releases, searches up to 100 recent releases per integration repository and reads the F5 chart directory. Missing matches, timeouts and rate limits can leave versions unavailable. Product links open the matched release when possible.

**Newer version available** is advisory. Compatibility testing and explicit approval are separate steps. Checking releases never updates software or changes approved versions.

The CLI candidate check includes govc, talosctl, kubectl, Helm and Litestream. It verifies archive and executable digests and exercises command interfaces on an isolated runner. Helm and Litestream checks include the flags used for installation, replication, retention and recovery. Run the separate [backup exercise](BACKUPS.md) before promoting a Litestream change. All five versions now participate in the tool directory name. Existing verified native binaries are copied from the older directory when possible. Preserve the prior directory for rollback.
