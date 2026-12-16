# Talos Cluster Manager · 16 December 2026

## Preview 14 · Administrator directory search

Added optional Keycloak, Microsoft Entra ID and SCIM 2.0 directory search with separate protected credentials, explicit account approval and audited lookups. Corrected guidance for Keycloak PAR HTTP 401 responses.

Release build, formatting, privacy scan and 52 isolated checks passed. Chromium exercised read-only Keycloak and SCIM fixtures, mobile results, account creation, disabled and linked entries, permission denial, PAR diagnostics and signed OIDC sign-in. Graph request checks used an isolated HTTP handler. Signed Entra fixtures verified matching and mismatched tenants. No live directory, tenant or cluster was accessed.

## Preview 13 · SSO diagnostics

Administrator logs identify failed OIDC requests by stage, HTTP status and recognized OAuth error code. Test SSO connection reports advertised PAR support. Authentication settings and TLS verification are unchanged.

The release build, 50 isolated checks, formatting and privacy scan passed. Chromium exercised a loopback provider with a rejected PAR request, checked redaction and login references, and verified discovery, TLS, PKCE, account matching and sign-in. The actual Keycloak rejection remains undiagnosed. No live infrastructure was changed.

## Preview 12 · Upstream compatibility

Linux ARM64 passed 49 isolated checks and all nine integration checks, including Argo CD chart 10.20.12 and kube-prometheus-stack 96.2.2. The candidate CLI run exercised kubectl 1.37.4 and Litestream 0.5.21, including browser-based cold recovery against local HTTPS S3 fixtures. Release build, formatting and privacy checks passed.

The weekly and manual workflow now uses authenticated GitHub metadata requests to reduce rate-limit failures. The [hosted run](https://github.com/1offdev/talos-cluster-manager/actions/runs/49585903999) passed both Linux architectures, the integration catalog and Compose startup. GitHub could not allocate a macOS runner on the first attempt. [Image verification](https://github.com/1offdev/talos-cluster-manager/actions/runs/49586712425) confirmed both Linux architectures and anonymous pulls. No pins changed. No live vCenter, Kubernetes or external S3 environment was tested.

## Preview 11 · Software updates and teardown review

Software updates separates the running manager, verified CLI versions and the integration catalog. Counts reflect successful manager records on clusters that have not been destroyed. External changes require independent verification. The teardown review lists only the cluster's reserved VIPs.

The release build, 48 isolated checks, formatting and privacy scan passed. Chromium verified the catalog against an isolated database, checked the five required CLI feeds and the Argo CD chart link against GitHub, and exercised the teardown review with simulated infrastructure. Desktop light and dark views and mobile dark layout were inspected. No approved versions or live infrastructure changed.

## Preview 10 · Administrator terminal

Added a read-only, streaming terminal with tabs and split views. The original administrator can explicitly assign cluster administrators. Existing users default to no elevation. The SQLite upgrade adds a role flag. See [terminal limits](OPERATIONS.md#browser-terminal).

Release build and 48 isolated checks passed. Chromium exercised four concurrent real CLI commands, both split orientations, history, completion, clipboard, a live kubectl watch against a loopback API, switching tabs, Ctrl+C, scratch cleanup, role changes, access denial and antiforgery. Inspected desktop light and mobile dark layouts. Optional Linux ARM64 Flux and Argo CD downloads, version output and tamper rejection passed. Live vCenter, Talos, Kubernetes and GitOps controllers were not contacted. No production performance benchmark was performed.

## Preview 9 · Account access

**My security** holds personal credentials and sessions. Administrators manage the provider in **Single sign-on**, preapprove SSO-only members in **Users** and review sessions under **Users → Active sessions**.

Browser tests with an isolated OIDC provider verified rejection of unapproved identities with group claims and case-only subject mismatches, scoped access, blocked local credentials, session revocation and conversion between sign-in methods. Workplace Keycloak remains untested.

## Preview 9 · Operational diagnostics

**Administration → Logs** streams sanitized manager events, with live pause and resume, filters, references, a support ZIP and 15-minute debug logging. Up to 500 recent events from the current process appear in the UI. The data volume retains four 5 MiB files by default. Compose separately rotates the container console. Existing Compose projects need the logging block and container recreation to change Docker retention. See [access without signing in](LOGS.md).

**Single sign-on → Test SSO connection** verifies discovery and signing keys from the manager. Custom PEM trust is scoped to the provider. Password, passkey and OpenID Connect failures include references where available. **Users** now opens a searchable directory with separate account editing.

- Release build, 47 isolated checks, privacy scan and both Compose configuration checks passed. Rotation tests covered concurrent writes, shrinking retention, debug expiry, restart and recovery from a failed file write.
- Browser tests verified live event delivery between sessions, pause and catch-up, reference search, access denial for members, session revocation, redacted ZIP and file output, Chromium passkeys, WebKit creation options and accessible desktop and mobile layouts. Native source and Linux publish tests checked fingerprinted assets, SSO script loading, WebSocket upgrade and the live viewer.
- A local HTTPS provider reproduced a pre-redirect certificate chain failure. Adding the test CA enabled discovery and signing key retrieval. Tests covered hostname and issuer mismatch, redirect rejection, timeout, PKCE, mapping and secret redaction. A simulated deployment and HTTPS S3 backup and recovery checks also passed.
- The workplace Keycloak environment, a live Kubernetes host, container log rotation under a running Docker engine and live cluster deployment were not tested. No live infrastructure was changed.

## v0.1.0-preview.6

Setup includes copyable commands for Docker Compose, standalone Docker and native installations. Recovery separates preparation, restore, startup and access review. The Bash script prompts for an optional UTC time. The sidebar consistently requires a saved vCenter for infrastructure pages. Appearance persists across Audit log filtering and browser history.

The Release build and all 46 isolated checks passed. Chromium covered command copying and fallback, initial navigation, audit filters in all three appearance modes, and responsive layouts. The copied Bash script passed argument and binary input checks with a local Docker substitute. Litestream recovery used an isolated HTTPS S3 emulator. Live infrastructure remains untested.

## v0.1.0-preview.5

The recovery kit instructions now apply across deployments. The [backup guide](BACKUPS.md) covers key storage by host. The encryption and kit format are unchanged. The Release build and 46 isolated checks passed. Chromium verified the platform-neutral form and downloaded a kit. Local HTTPS S3 recovery checks passed, including restart, restore and recovered administrator login.

## v0.1.0-preview.4

Deployment details now opens one task at a time. Use the section buttons on desktop or the section picker on a phone. Maintenance explains all nine operations, their risks and follow-up checks. Paused work opens on the relevant task where permitted.

- **Infrastructure → GitOps** shows Flux and Argo CD controller and sync records. Review the Kubernetes resource list without repository credentials and use the CLI checks for independent inspection.
- **Fleet health** shows live per-node versions and seven days of sanitized failed and unknown check details. Older totals cannot be explained retroactively.
- **Alerts → Configure alerts** supports optional authentication, explicit test delivery and seven opt-in [activity categories](ACTIVITY.md). Changing a destination or its credentials cancels pending deliveries.
- Custom S3 endpoints default to `us-east-1` for signing when the region is blank. AWS requires an explicit region.
- Software updates opens the matching upstream release. Verified the Argo CD 10.20.12 link in Chromium and confirmed HTTP 200 on GitHub.

### Preview 4 verification

Locked restore and Release build passed with zero warnings or errors. All 46 isolated checks passed, including webhook signing, loopback mutual TLS, recovery, redaction and health detail retention. Chromium exercised setup through teardown, recovery, all nine operation guides, machine configuration, access controls, Fleet health, GitOps review and webhook settings. Axe-core reported no violations under the sampled WCAG 2.0 and 2.1 A/AA tags across 33 desktop and mobile states. Manual assistive technology review remains outstanding.

Linux development and published builds served all 17 referenced asset URLs and established interactive Blazor sessions. Local Nginx and Traefik checks passed. Litestream passed recovery checks with a local HTTPS S3 emulator. Compose validation and a local ARM64 image build passed. All test hosts were stopped. No external notifications were sent. The live validation limits below still apply.

## Published baseline · v0.1.0-preview.3

The [roadmap](ROADMAP.md) separates implemented work from [lab checks](LAB-CHECKS.md) and later enterprise validation.

### Changes since preview 2

The console now has shared navigation for infrastructure and administration, a compact phone menu, filterable inventory tables, a capacity summary during creation and section links inside deployment details. The existing T mark uses three blue facets across the header, sign-in, favicon and README. Inter and Heroicons are served locally.

- [Audit log](AUDIT.md) distinguishes account approvals, downloads, sign-ins and system actions. Local retention is bounded. Keep independent copies for evidence.
- Administrators can assign grants through **Users → Groups** (`/groups`). Direct and local group grants combine. Signed OpenID Connect group mappings require a linked account and a provider sign-in. Recovery disables groups for review.
- Members can register passkeys. Per-cluster grants can expire. Both account types can rotate their password and end sessions. The administrator can revoke another user's session.
- Fleet health tracks observed versions, patch paths, certificate dates and hourly check counts. Administrators can download an aggregate diagnostic ZIP. Configuration rollback applies to the five supported scheduling labels.
- Backup health, offline snapshot verification and read-only vCenter inspection help operators investigate after a restore. Quorum and real recovery remain operator decisions.
- Integration health covers controllers and GitOps sync. Setup options include a retained vSphere StorageClass and an HTTPS listener. Slack and Teams webhook formats are opt-in.
- On-demand public release comparison and isolated candidate checks now cover the manager catalog and all five CLI tools respectively. No candidate was promoted.

Run `dotnet run --project Manager --urls http://localhost:5080` from the repository root with the pinned SDK. Before updating an existing installation, stop it and preserve its database and protection keys. See [operations](OPERATIONS.md) and [macOS Keychain](Manager/Security/KEYCHAIN.md).

## Features and recovery

- [Accounts and configuration](ACCESS-AND-CONFIGURATION.md) covers local accounts, optional OpenID Connect links, per-cluster permissions, templates and machine drift. Editing is limited to supported scheduling labels. Keep local administrator access for recovery.
- Multiple vCenter connections retain separate inventory identities. [Environment profiles](ENVIRONMENTS.md) describe folders and resource pools. Use a dedicated VM parent folder and the limited-account guide in vCenter settings. DHCP and a network-approved control-plane VIP are required. A failed ping cannot establish availability.
- [Maintenance](MAINTENANCE.md) covers worker changes, node operations, approved patch upgrades and client credential rotation. Review UTC start windows and paused operations. Old certificates remain valid until expiry. [Rollback](ROLLBACK.md) requires explicit approval and an eligible Talos installation.
- [Monitoring](MONITORING.md) covers live status, comparisons, logs and alerts. [Integrations](INTEGRATIONS.md) documents controller prerequisites, installation and the separate GitOps confirmation. Flux and Argo CD reconcile directly from Git. Keep secure copies of kubeconfig and talosconfig outside the manager so operators can use kubectl, Helm and talosctl independently.
- [Database backups](BACKUPS.md) support one S3 replica of the manager database. Keep a current encrypted recovery kit and its passphrase separately outside the installation. Recover into fresh directories. Review paused jobs and reconfigure access and replication before resuming operations. [Etcd recovery](ETCD-RECOVERY.md) uses operator-guided native Talos recovery. Back up application data and volumes separately.

## Verification

| Area | Result |
| --- | --- |
| Build | Locked restore, formatting, Release build with zero warnings or errors, isolated Checks suite (40 passes), candidate CLI run (50 passes including repeated checks), Compose validation and local ARM64 image build passed. |
| Infrastructure | Real govc against local vcsim, kubectl against a loopback HTTPS fixture and Talos configuration validation passed. Simulated tests covered duplicates, timeouts, ambiguous mutations, restart, cancellation and redaction. |
| Browser | Isolated Chromium flows covered setup, both themes, deployment, account restrictions and revocation, member passkeys, expiring grants, signed test OIDC group matching, stale mapping rejection, audit filtering, fleet health, maintenance, integration queue and pause, and two vCenters with overlapping VM IDs. |
| Accessibility and layout | Chromium keyboard and responsive checks passed from 320px to desktop. Axe-core 4.10.3 found no violations in 23 sampled states using WCAG 2.0 and 2.1 A/AA tags. This is partial automated coverage. Manual assistive technology testing remains outstanding. |
| Recovery | Real Litestream 0.5.20 against a local HTTPS Moto S3 emulator passed private CA, sync, snapshot, restart, latest and point-in-time restores, wrong-passphrase rejection, overwrite refusal and recovered administrator login. Scheduled and manual etcd uploads used synthetic bytes. Offline checks covered authenticated retrieval, tamper rejection and overwrite refusal. |
| Packaging and HTTP | Verified pinned tool downloads and nine integration artifacts. Rendered six charts offline with Helm 4.3.3. Linux development and published assets returned HTTP 200 and Blazor upgraded with HTTP 101. Loopback Nginx and Traefik TLS checks passed. See [proxy configuration](REVERSE-PROXY.md). |

## Limits

**Live cluster deployment was not tested.** Credentials and deployment settings will be supplied at runtime. No live infrastructure was modified. Guest address reporting, bootstrap, live maintenance, controller installation, Git reconciliation, webhook delivery, production S3/KMS and real disaster recovery remain unverified. This run did not exercise native macOS, physical passkeys, a production identity provider, or live Compose networking. Live GHES and F5 testing is deferred to an authorized enterprise environment.

Cancellation retains resources. Check recorded VM IDs, placement and vCenter tasks before retrying. Uncertain bootstrap requires evidence of etcd membership. Teardown is separately confirmed and destructive. It leaves folders and external storage in place. Prior backups may retain secrets.
