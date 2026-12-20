# Talos Cluster Manager roadmap

This checklist tracks source changes separately from lab validation. A checked item means the feature has isolated coverage. The [verification report](FINAL-REPORT.md) lists the environments tested. Keep native access through talosctl, kubectl, Helm and vCenter available throughout.

## Preview 2 baseline

- [x] Multiple vCenters, VM folders, resource pools, DRS placement, VIP reservations and confirmed teardown
- [x] Cluster creation, templates, read-only rediscovery, maintenance windows and worker lifecycle
- [x] Reviewed Talos and Kubernetes patch paths, eligible Talos rollback and client credential renewal
- [x] Scoped accounts, optional OpenID Connect, protected credentials and administrator passkeys
- [x] Litestream streaming to one S3 replica, encrypted recovery kit and separate etcd snapshots
- [x] Monitoring, alerts, optional controller installs and initial GitOps synchronization

## Preview 3

- [x] Shared responsive console, keyboard navigation, inventory filters, deployment sections and capacity review
- [x] [Audit log](AUDIT.md) with separate operator approvals and system events, UTC filters and JSON export
- [x] [Expiring per-cluster access](ACCESS-AND-CONFIGURATION.md), member passkeys, self-service local password changes and targeted session revocation
- [x] Local groups and exact OpenID Connect group mappings for linked accounts
- [x] [Fleet health](MONITORING.md), next approved patches, observed node version drift, client expiry, seven days of hourly check counts and a diagnostic ZIP
- [x] [Restore drills and snapshot schedules](BACKUPS.md), [offline etcd verification](ETCD-RECOVERY.md) and read-only VM comparison after database recovery
- [x] Reviewed rollback of five scheduling labels with configuration drift protection
- [x] All five CLI candidates, isolated tool directories and on-demand [release comparison](OPERATIONS.md)
- [x] [Integration monitoring](INTEGRATIONS.md), Flux and Argo CD sync observations, Slack and Teams webhook payloads
- [x] Optional vSphere StorageClass and Envoy HTTPS listener with explicit prerequisites

## Preview 4

- [x] Direct deployment task navigation and contextual guidance for nine maintenance operations
- [x] GitOps fleet view, controller status, CLI checks and credential-free resource previews
- [x] Failed and unknown health check details with timestamps, suggested checks and live node versions
- [x] Authenticated webhooks, test delivery and separate [activity notifications](ACTIVITY.md)
- [x] Optional signing region for custom S3 endpoints
- [x] Software updates links directly to matched upstream GitHub releases

## Preview 6

- [x] Copyable setup, recovery and diagnostic commands with manual fallback
- [x] Consistent first-run navigation and appearance across page transitions

## Preview 18

- [x] [GitOps exports and draft pull requests](GITOPS-ADOPTION.md), multi-namespace bootstrap and ownership checks
- [x] [Security posture review](SECURITY-REVIEW.md) and [opt-in security controllers](SECURITY-INTEGRATIONS.md)
- [x] [Runner scale set setup](RUNNERS.md) for GitHub.com and GHES
- [x] [Cilium and Hubble Relay](CILIUM.md) for new lab clusters and read-only network migration review

## Preview 19

- [x] [Worker group creation and batch additions](MAINTENANCE.md) with individual removal and restart recovery
- [x] [Automatic worker scale-out](AUTOSCALING.md) with per-group limits and cooldowns
- [x] Verified snapshot and quorum checks for one ↔ three control planes

## Lab validation

Use a disposable cluster with approved addresses, tested backups and permission to make changes. Start with [the lab checklist](LAB-CHECKS.md).

- [ ] Native macOS upgrade, physical passkeys, limited vCenter account and trusted certificate chain
- [ ] Creation through teardown, manager restart during provisioning and recovery from a stale database
- [ ] Talos and Kubernetes rolling maintenance, rollback, scaling and worker replacement
- [ ] S3 retention and recovery drills, offline etcd verification and separate cluster recovery exercise
- [ ] Isolated GitOps adoption, fresh-cluster reconciliation and independently tested secret delivery
- [ ] Security webhook, kernel sensor, backup restore and Cilium networking checks
- [ ] Private GitHub repository runner registration, network isolation and scale-to-zero
- [ ] GitOps continuity while the manager is stopped, webhook delivery, storage and gateway behavior
- [ ] Linux Compose deployment behind HTTPS, update and rollback with persistent data

## Usability fixes

- [ ] Separate **Automatic scale-out** from manual worker changes in Maintenance. Label the policy as optional and make clear that **Add worker** runs independently.
- [ ] Let administrators set an optional cluster display name in TCM. Show the permanent cluster name underneath and support search by either name. Keep Talos, Kubernetes, vCenter and integration references unchanged.
- [ ] Explain during cluster creation that operators can edit the generated name before deployment and that the name becomes permanent afterward.
- [ ] Default the cluster list to **Active deployments**. Keep destroyed clusters available through the deployment filter.

## Further development

- [ ] Longer-term audit forwarding, email notifications and integration lifecycle management
- [ ] Broader verified version paths, reusable maintenance policies and reviewed bulk changes
- [ ] Recovery of full management for imported clusters with independently verified secrets
- [ ] Control-plane replacement, DRS-separated worker changes and failure remediation
- [ ] Automatic scale-in, expanded DRS policies, custom Image Factory extensions and offline installation
- [ ] Additional backup destinations, persistent monitoring storage, PVC and snapshot lifecycle
- [ ] Route and certificate lifecycle, deeper diagnostics, broader configuration rollback and infrastructure exports

## Enterprise follow-up

- [ ] GHES authentication, runner scale sets, isolation and live autoscaling validation
- [ ] F5 BIG-IP routing, pool membership, health checks, partition boundaries and live failover validation

GHES and F5 testing require a separately authorized enterprise environment. Neither is a home lab prerequisite.
