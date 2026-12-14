# Talos Cluster Manager · 14 December 2026

## HTTPS proxy support

- Added [opt-in proxy settings](REVERSE-PROXY.md), a Compose override and Nginx and Traefik examples. Both Compose modes passed configuration validation. The proxy override removes the host port.
- Tested Nginx 1.26.3 and Traefik 3.8.2 directly over loopback TLS with Chromium, an isolated manager, a virtual authenticator and a signed test OIDC provider. Secure cookies, Blazor WSS status 101, passkey enrollment and login, OIDC callbacks and rejection of untrusted peers and wrong hosts passed. Traefik forwards secure upgrades as `wss`. The manager handles this after validating the forwarding peer.
- Run `dotnet build -c Release`, then `python3 Checks/reverse_proxy.py` and `python3 Checks/reverse_proxy.py --traefik` on Linux with the respective proxy binary, OpenSSL, Selenium, Chromium and ChromeDriver available. Nginx Proxy Manager and live Docker networking remain untested.

## Public release preparation

- Added a [GitHub Container Registry workflow](.github/workflows/publish-image.yml) for published releases, native builds for two Linux architectures and an anonymous pull check. See [first-release steps](OPERATIONS.md#github-container-registry). Publishing and hosted Actions remain untested.
- Added local deployment exclusions and [third-party notices](THIRD-PARTY.md). The Linux ARM64 image was rebuilt. Verified the included licenses, exported application files, non-root configuration, isolated startup and restart. The source privacy check and Gitleaks snapshot scan found no matching secrets. Scans do not guarantee the absence of sensitive data.

## Managed tools and container packaging

- [Operator guide](OPERATIONS.md) covers native startup, Compose, local access, persistent volumes, recovery and candidate checks. The single manager process uses a private toolset. No Homebrew or system binary is selected.
- All twelve official downloads matched their SHA-256 pins across Linux and macOS on AMD64 and ARM64. Linux ARM64 ran the approved clients. Both approved and isolated candidate checks passed, including the VMware simulator and HTTPS Kubernetes probes. The candidate used kubectl 1.37.4. The approved pin remains 1.37.1.
- Release build, integrity failures, missing tools, symlinks, replacement checks, Chromium version panel, published assets and Blazor connectivity passed. Reviewed desktop and mobile layouts.
- Compose configuration and Docker build checks passed. Built the Linux ARM64 image and verified the bundled tools as UID 1654. Extracted its payload and ran it directly in the sandbox with isolated data and no usable PATH. Health, setup token and key continuity across restart and refusal of missing bundled tools passed.
- No nested application container was launched. Actual Compose volume mounts, published ports, other host platforms and the hosted CI workflow remain unverified. No live infrastructure was modified. The sandbox app is stopped.

## Review summary

- Chromium reproduced an Identity rejection with a virtual authenticator wrapped in an incomplete password-manager JSON converter. Explicit WebAuthn byte serialization passed enrollment and sign-in. Altered origins were rejected. Registration now reports known Identity failure categories without exposing raw exceptions. The actual 1Password extension and macOS remain unverified.

- WebKitGTK reproduced the passkey registration failure. WebKit sent a null origin under the default no-referrer policy. The passkey request now specifies a same-origin policy. The WebKit check reached credential creation and confirmed rejection of null origins. Chromium completed the virtual authenticator flow. Safari on macOS remains untested.
- Recovery distinguishes new imports, existing deployments and identity conflicts. A matching completed deployment with unreadable downloads offers repair using an original talosconfig backup.

- **Security** offers [passkeys](PASSKEYS.md) and optional OAuth 2.0 sign-in through OpenID Connect for one approved administrator subject. Local password access remains available. Direct SAML is unsupported. [Local startup and configuration](README.md#run-locally) use localhost for WebAuthn.
- Chromium tested registration, origin and CSRF rejection, replay prevention, sign-in and removal with a virtual authenticator. An isolated provider with signed tokens verified code flow, PKCE, subject denial, encrypted settings and revocation. Real identity providers and physical authenticators remain untested.
- [Cluster layouts](README.md#cluster-layout) include combined nodes, named worker groups, saved profiles and optional mandatory DRS separation. The pinned Talos CLI validated scheduling, label and taint configuration. Loopback vcsim verified DRS membership and custom group rediscovery. Isolated tests covered uncertain rule creation. ARC and storage presets provision VM capacity only.
- [Rolling rollback](ROLLBACK.md) is opt-in after an eligible managed upgrade. Chromium exercised version review, upgrade and rollback with test adapters. Tests covered interruption, ambiguous results and partial recovery. No live rollback was performed. Talos confirms fallback availability only when invoked.

## Rolling Talos upgrade

[Operator instructions](README.md#rolling-talos-upgrades) cover the verified patch path v1.14.7 → v1.14.8. Kubernetes stays unchanged. Imports remain read-only. Operators supply backups. The worker records each node before the upgrade call, waits for the drain and reboot, then verifies versions, Talos, etcd, the API and Ready, uncordoned nodes. Interrupted upgrades pause for review. No automatic rollback or blind command replay.

The Release build and isolated tests passed for serial execution, duplicate rejection, version drift, health and cordon checks, cancellation, restart, ambiguous results, redaction and credential retention. Chromium exercised confirmation and completion across refresh with an isolated adapter. The pinned [talosctl version command](https://github.com/siderolabs/talos/blob/v1.14.8/cmd/talosctl/cmd/talos/version.go) provides server-only JSON through a hidden flag. Recheck this contract when changing the CLI pin. A live upgrade, drain and reboot remain untested.

## Latest review

- Added [environment profiles and confirmed child pool creation](ENVIRONMENTS.md), release selection, searchable labels, VIP removal confirmation and optional Gateway and F5 reservations. No external networking changes are made.
- The open dashboard records observed IP and MAC changes and charts node CPU and memory when complete Metrics API data is available.
- **Recovery** finds manager-marked VMs in a selected folder and its direct children. A matching talosconfig backup and a complete, healthy cluster are required for import. Imports support monitoring and downloads only. Prior deployment secrets and history require original backups.
- Linux checks passed for all four release combinations, isolated Keychain migration, VIP conflicts, node history, profile persistence, pool interruption and safe kubeconfig handling. Chromium covered both themes, profile saving, child pool confirmation, charts, VIP removal cancellation, import, rejection of duplicate recovery and replacement of a damaged download. Loopback govc tests covered child pool permissions, discovery and incomplete groups.
- Native macOS Keychain prompts and live cluster operations remain unverified. The sandbox application is stopped for local execution.

## Dashboard and network-approved VIP pool

The dashboard provides searchable cluster and machine views, per-node readiness, copyable VM IDs, recent activity and contextual field help. A successful deployment records historical completion. Current readiness uses read-only Kubernetes API probes at the VIP. Samples are shared across tabs, bounded to three simultaneous probes and labeled stale after 45 seconds. The monitor checks API readiness, node conditions and optional resource metrics. The [extended panels](MONITORING.md) poll etcd, services, topology, workloads and events while open. vCenter performance samples are retained for up to a day. Service logs expose sanitized summaries only.

Startup adds the VIP table if missing and leaves older deployment records intact. The pool starts empty. Only administrator-entered approvals can be selected. Checks consider recorded cluster and retained VM addresses, plus node IPs from the latest successful Kubernetes sample in memory. The manager rechecks availability inside the SQLite submission transaction. A unique VIP index protects concurrent submissions. Readiness failures leave recorded addresses blocked. Live-only observations are lost on process restart. Verify network reservations independently.

Release checks cover schema upgrade, explicit approval, batch validation, conflicts, release, sample caching, status changes, timeout handling, cleanup and redaction. `python3 Checks/kubectl_probe.py` verifies the kubectl requests over HTTPS with an isolated local server. Real vCenter and Kubernetes infrastructure were not contacted.

## VM folders, limited vCenter access and teardown

Open **vCenter settings → Set up a limited vCenter account** for SSO account creation, four custom roles, assignment scopes and verification. Keep the VM role confined to a dedicated parent folder. vSphere inheritance grants access to all descendants regardless of creator. Only place manager workloads there. Optionally set `TALOS_MANAGER_VM_ROOT` to the exact parent ID shown in Placement before startup. This also restricts existing deployments, which keep their original placement. No account or permission is created automatically.

New clusters use a named child folder, defaulting to the cluster name. Review distinguishes creation and reuse. A non-empty folder requires acknowledgment. The worker saves the folder ID before importing and rechecks it on recovery. Folder visibility depends on the account's permissions.

**Deployment details → Review teardown** lists confirmed VM IDs and disk impact. Type the cluster name to authorize permanent power-off and deletion. No drain, snapshot or backup is performed. VM identity, ownership marker, placement, disk count and size, and delete and power-off privileges are checked before destruction. New configurations also record disk identity. Verify disks manually for older records. Unconfirmed imports block teardown. An interrupted teardown pauses for a new confirmation. The worker retains the folder, external storage and history, clears cluster secrets and downloads from the active record, and releases the name and VIP. Prior backups may retain secrets.

The Linux Release build and isolated tests passed, including ambiguous folder creation, teardown interruption, recovery and reservation reuse. Chromium covered the account guide, occupied-folder acknowledgment, typed confirmation and removal of downloads. Loopback vcsim with real govc covered folder creation, OVA import, ownership and disk checks, VM deletion and folder retention. A test adapter removed the delete privilege from the simulator role response to verify refusal. No live vCenter user, permission, VM or folder was changed. A real limited account and native macOS execution remain unverified.

Privilege references include Broadcom's [ImportVApp](https://developer.broadcom.com/xapis/vsphere-web-services-api/latest/vim.ResourcePool.html#importVApp), [CreateVM](https://developer.broadcom.com/xapis/vsphere-web-services-api/latest/vim.Folder.html#createVm) and [ReconfigVM](https://developer.broadcom.com/xapis/vsphere-web-services-api/latest/vim.VirtualMachine.html#reconfigure).

## Operation and recovery

See [local setup](README.md) for startup and first-run administration. Stop the current process before restarting with the same command. For a Linux sandbox, run `./restart.sh` from the repository root to republish and restart. The sandbox launcher listens on all interfaces. Restrict access to a trusted loopback forward and do not expose HTTP to an untrusted network.

Use an HTTPS vCenter URL such as `https://vcenter.example.com/`. The first-run form has no default destination. The host name or IP must match the certificate. For private PKI, enter a trusted issuing CA. The manager validates PEM, passes a temporary trust bundle to govc via `GOVC_TLS_CA_CERTS` and removes it afterward. TLS verification stays enabled. Image Factory uses system trust.

DHCP and a reserved IPv4 VIP on the control-plane network are required. A failed ping does not establish availability. The default five VMs require 14 vCPUs, 28 GiB RAM and 250 GiB virtual disk. Allow for VMware overhead. Preflight checks are a snapshot. Verify vCenter and ESXi upload connectivity, guest registry access, manager access to Talos TCP 50000 and VIP TCP 6443, and permission propagation to new VMs.

## Verification

- Microsoft [release metadata](https://dotnetcli.blob.core.windows.net/dotnet/release-metadata/11.0/releases.json) listed .NET 11 as active through 2028-11-14. SDK 11.0.101 passed SHA-512 verification. ASP.NET Core and EF Core SQLite 11.0.1 are pinned through the SDK and package lock. Release build passed with zero warnings or errors. Formatting and NuGet transitive vulnerability checks passed.
- Verified official downloads of govc 0.56.2, talosctl 1.14.8 and kubectl 1.37.1 using published digests. Use `install-sdk.sh` for the Linux ARM64 SDK. Native startup provisions the managed CLI tools. The SDK requires libicu76. See [Talos verification](Manager/Talos/VERIFICATION.md) for the amd64 guest OVA, extension, pins and provenance limits.
- `dotnet run --project Checks` passed real Talos config generation and validation, process timeout and cancellation, synthetic node readiness, SQLite uniqueness, secret protection, success, ambiguous imports and bootstrap, cancellation, worker interruption and recovery.
- `./VmwareChecks/run.sh` passed with real govc, a verified Factory OVA and an isolated local VMware simulator. Covered certificate rejection and trust, inventory, roles, capacity rejection, import, disk resizing, guestinfo injection, hardware, power, drift and duplicate prevention.
- Chromium exercised setup rejection and success, settings, credential errors, placement, preflight, progress across refresh, pause, retry, authenticated download, logout and login with isolated test adapters. Inspected desktop and mobile layouts. To repeat on Linux, run `dotnet run --project Checks -- --browser` and pass its printed temporary directory to `python3 Checks/browser.py` from another shell with Selenium, Chromium and ChromeDriver installed. Stop the test host after testing.

## Limits and recovery

**Live cluster deployment was not tested.** Live credentials and deployment configuration are supplied separately at runtime. No live infrastructure was changed during verification. Actual guest IP reporting, bootstrap, etcd health and Kubernetes readiness remain unverified.

One worker processes jobs serially. Cancellation retains VMs. Inspect recorded IDs and vCenter tasks before retrying. An uncertain import requires a matching VM with the expected marker and placement. An uncertain bootstrap requires evidence of existing etcd membership. If evidence is absent the job stays paused. Use the protected talosconfig with the first control-plane IP to investigate. There is no forced bootstrap replay, scaling or Kubernetes upgrade. Teardown is a separate confirmed action.

State and logs are under `~/.local/share/talos-manager/`. Data Protection seals credentials and artifacts. The private key directory is `~/.config/talos-manager/keys/`. Fresh macOS installs store key material in [Keychain](Manager/Security/KEYCHAIN.md). Existing file-based rings require explicit migration. Temporary CLI files are confined to private scratch storage and cleaned on completion or next startup. Retain the database and keys separately in secure backups while stopped. Losing the keys prevents decryption of the original ciphertext. Audit records persist. Successful teardown releases name and VIP reservations. This initial schema uses EF EnsureCreated. Cross-version migrations and disaster recovery from external backups were not tested.

## Runtime verification

- Static asset checks on Linux covered ordinary and Development builds, Release and published execution from an unrelated directory. Fingerprinted CSS, fonts, scripts, SVG and Blazor assets returned HTTP 200. The Blazor WebSocket upgraded with HTTP 101. Run `python3 Checks/static_assets.py` with Selenium, Chromium and ChromeDriver to repeat.
- Tests covered private CA trust, certificate chain and hostname errors, malformed PEM, error redaction, temporary CA cleanup and proxy isolation.
- Guest IP discovery allows migration to proceed. Before VM changes, the worker polls queued and running tasks for up to five minutes. Tests covered cancellation, timeout and fresh VM state after a migration.
- Original source is licensed under 0BSD. The public source tree uses placeholders for configuration. Git author settings, data, keys and generated artifacts are separate from the distributable source. Review the [license notices](README.md#license) before redistribution.

The isolated Chromium workflow passed in light and dark themes. It covered help and Escape dismissal, automatic capacity updates, rejected VIP input, deduplication, selection restricted to available addresses, cluster and node conflicts, search, VM ID copying, readiness changing without manual refresh, teardown release and removal from the approved pool.
