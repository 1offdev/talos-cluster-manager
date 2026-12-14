# Talos Cluster Manager · 14 December 2026

## Review build

This report covers `v0.1.0-preview.2`. The sandbox application is stopped.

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
| Build | Locked restore, formatting, Release build with zero warnings or errors, isolated Checks suite, Compose validation and local ARM64 image build passed. |
| Infrastructure | Real govc against local vcsim, kubectl against a loopback HTTPS fixture and Talos configuration validation passed. Simulated tests covered duplicates, timeouts, ambiguous mutations, restart, cancellation and redaction. |
| Browser | Isolated Chromium flows covered setup, both themes, deployment, account restrictions and revocation, signed test OIDC, maintenance, integration queue and pause, and two vCenters with overlapping VM IDs. |
| Recovery | Real Litestream 0.5.20 against a local HTTPS Moto S3 emulator passed private CA, sync, snapshot, restart, latest and point-in-time restores, wrong-passphrase rejection, overwrite refusal and recovered administrator login. Scheduled and manual etcd uploads used synthetic bytes. |
| Packaging and HTTP | Verified pinned tool downloads and nine integration artifacts. Rendered six charts offline with Helm 4.3.3. Linux development and published assets returned HTTP 200 and Blazor upgraded with HTTP 101. Loopback Nginx and Traefik TLS checks passed. See [proxy configuration](REVERSE-PROXY.md). |

## Limits

**Live cluster deployment was not tested.** Credentials and deployment settings will be supplied at runtime. No live infrastructure was modified. Guest address reporting, bootstrap, live maintenance, controller installation, Git reconciliation, webhook delivery, production S3/KMS and real disaster recovery remain unverified. This run did not exercise native macOS, live Compose networking or a new registry release.

Cancellation retains resources. Check recorded VM IDs, placement and vCenter tasks before retrying. Uncertain bootstrap requires evidence of etcd membership. Teardown is separately confirmed and destructive. It leaves folders and external storage in place. Prior backups may retain secrets.
