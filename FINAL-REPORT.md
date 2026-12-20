# Talos Cluster Manager · 20 December 2026

## Preview 25 · GitOps monitoring, compatibility checks and contextual help

Ask TCM explains a virtual IP address before describing reservations. Chromium verified the VIP column heading and a saved address. Destroyed clusters identify the former address as historical.

### GitOps on monitor-only imports

Imported clusters now report read-only Flux and Argo CD observations separately from installation records. Detection covers standard TCM workloads and bootstrap names. The isolated checks and Chromium exercises covered controller readiness, absent resources, sync read failures, filtering, read-only inspection and the managed installation flow. No live cluster was queried.

### Compatibility checks and version labels

Software updates separates installed tools, pinned versions, catalog offers, installation records and upstream releases. Related help and workflows now describe the scope of each check. The compatibility workflow freezes one proposal for all CLI runners and produces a review artifact after they pass. Release checks now validate the pinned catalog before image builds. No pins changed.

On Linux ARM64 the pinned tools and a proposal with kubectl 1.38.0 and Litestream 0.5.21 passed isolated checks, including simulated vSphere and all 20 catalog manifest checks. The proposal also passed HTTPS S3 recovery with an isolated test service. Chromium covered release comparisons, installation history and deployment flows. These checks did not install workloads on a live cluster. The revised GitHub Actions jobs and other platforms have not run here.

## Preview 24 · Management mode and control help

Clusters, deployment details and fleet health identify Managed and Monitor only records. Select the badge to review what the current instance can do. These labels describe local capabilities. They do not detect other managers or confer new permissions.

Ask TCM now explains dashboard navigation, terminal actions and additional controls across the console using explicit descriptions. Browser checks exercised all six dashboard scrolling controls and F2 Monitor without triggering navigation. Reviewed both themes and mobile badge help. The Release build, 72 isolated checks and privacy scan passed. No live infrastructure was used.

A six-question local comparison with Granite enabled and disabled returned the same guide topics. Granite highlighted sentences for two questions. This small sample demonstrates the interface behavior only.

## Preview 23 · Running cluster import and manager notifications

Under **Administration → Software updates**, admins can enable daily checks of the published quick-install image. Newer tags trigger a header link to release notes and copyable Compose and Kubernetes references. The deployment stays under operator control. Tests used isolated release metadata to check opt-in, restart, caching, invalid tags, notification visibility and disabling.

Recovery searches all visible descendants of the selected VM folder and accounts for worker scaling. The original talosconfig lets TCM detect and display the API VIP from the running control plane. Import checks that address again, verifies live Kubernetes membership and registers the VIP in the same transaction as the cluster. No prior pool entry is required. It restores monitoring and downloads only.

Release build and 72 checks passed. The isolated vCenter simulator covered nested folders, sibling isolation and worker additions and removals. Chromium exercised a simulated seven-node import starting with an empty pool and confirmed one VIP in use. Local kubectl and SQLite tests covered endpoint validation, conflicting reservations, duplicate prevention and rollback. Reviewed both themes. No live vCenter or cluster was tested or changed.

## Preview 22 · First-run token lookup

The setup page and operator guide now cover deployments launched under another Compose project. Operators can copy commands to identify the running container and retrieve the token directly. The manager requires no Docker socket access. Chromium checks exercised clipboard contents, invalid token rejection, successful setup and token removal using an isolated instance. No commands were run against the operator’s deployment.

## Reverse proxy diagnostics

HTTP 400 responses and manager logs distinguish untrusted IPv4 and IPv6 connections, forwarded scheme, public host or port, and WebSocket origin failures. Rejections include a request reference and disable caching. No trust settings were widened. See [dual-stack configuration](REVERSE-PROXY.md#dual-stack-docker-networks).

The Release build passed. Loopback checks reproduced an IPv6 rejection with IPv4-only trust and confirmed both families with two trusted addresses. Chromium through Nginx verified stylesheets, secure cookies, Blazor WebSockets, passkeys and a test OIDC callback. The external installation was not accessed.

## Ask TCM · Scope and session recall

Questions without sufficient guide evidence get a scope explanation. Granite can disambiguate supported candidates. Recent-question recall uses the existing 12-exchange session window, skips recap requests and preserves the prior guide topic. No transcript goes to the model.

Recap entries jump to the exact earlier answer within the panel. Back to recap restores focus to the selected entry without resubmission. The recap uses one history slot and links expire with the original exchanges. Chromium checks covered desktop and mobile widths, keyboard activation, drafts, duplicate questions and expired entries.

Release build, 71 isolated check groups, privacy checks and Chromium flows with Granite enabled and disabled passed. Verified the programming examples, relevant cluster tasks, recent questions, clear and session isolation. Inspected light and dark views. The development ranker check returned 144 direct matches, 63 additional suggestions and 46 misses across 253 examples. This reflects a tradeoff in coverage and does not measure independent accuracy. Ambiguous wording can still produce misses or incorrect matches.

## Grouped help and control-plane scheduling

Ask TCM groups command headings with their instructions and cluster names with their recorded layouts. Copy remains separate. Command text stays out of chat. Health uses existing Kubernetes node observations to count uncordoned control planes without hard taints. Import retains observed roles and leaves the original scheduling choice unknown.

Release build passed with no warnings. All 71 isolated checks passed, including Compact and imported layouts, cordons, taints, missing data and stale samples. Chromium exercised grouped selection and a simulated 2-of-3 scheduling count in the manager. Reviewed light and dark views. No live cluster or vCenter changes.

## Ask TCM · Screen selection

- **Explain item** answers immediately and preserves the draft. **Select & ask** attaches the item to questions until removed. The browser rechecks the selection on each submission. Clicking a target does not run its action.
- The picker reads numeric, date and checkbox state and reviewed text settings, option captions and read-only metrics. Calculations can include the displayed cluster plan, named groups and log rotation limits. Selected Network cells show the VM’s last recorded IPv4 and MAC addresses. Supported VIP fields, fleet totals and capacity values use the displayed configuration. Ambiguous sizing questions prompt for a specific field. The picker skips arbitrary text and secrets and uses no inference, external service or live infrastructure query. Answers can contain safe settings and share the existing session history.
- Release build and publish, 71 isolated test groups, focused assistant, license and privacy checks passed. Chromium tests covered keyboard selection and cancellation, disabled navigation, sign-out and submit interception, password getter isolation, mobile width, light and dark themes, preserved drafts and recalculation after changing worker RAM. Chromium also verified separate IP and MAC answers on two fixture VMs and a 12 GiB projection from the worker summary. Browser tests used isolated fixtures. No live vCenter changes or deployment tests.

## Machine navigation

- Machine names now open diagnostics in place of the inventory. Previously they appended details after the table, which could leave the result off-screen. Back to machines preserves the filters and returns focus to the originating button when available.
- Tested with a filtered list at desktop and phone widths in Chromium, including opening the last row, loading its report and returning. Verified Ask TCM can select a machine name without opening the report.

## Preview 20 · Ask TCM conversation and navigation

- Greetings, product identity and the current model setting are handled before topic search. Only predefined destinations can be opened. The guide respects connection prerequisites, account roles and deployment section availability. It does not pass AI text to navigation or command handlers.
- Release build and publish, all 71 isolated groups, focused assistant checks, licensing checks and Chromium flows passed. Verified the initial vCenter prerequisite, in-place New cluster navigation with a draft, My security in the same tab, the selected deployment’s Maintenance section, and the guide with Granite on and off. Inspected light and dark layouts. Browser fixtures used isolated data.
- Navigation preserves the conversation. Switching between full pages creates a new Blazor circuit and can discard unsubmitted workspace edits. On small screens close the panel to see the destination. Questions beyond the guide can still require clarification.

## Preview 20 · Optional local Granite

- Open **Ask TCM → Local AI → Enable Granite** as the administrator. [Setup and offline instructions](ASK-TCM.md) cover CPU requirements, verified downloads and storage. The default guide still works without setup. No model files or llama.cpp binaries are distributed in TCM.
- Verified the 236,985,760-byte IBM Granite 4.0 Nano 350M Q4_K_M GGUF and official llama.cpp v1.2.0 (b13368) archives for Linux ARM64, Linux x64 and Apple silicon against publisher SHA-256 values. The stable release’s `nightly-tag.txt` points to b13368. Both tags resolved to commit `7b923e60af99239b876f33c192b736623ab573cf`. All three runtime archives carried the same MIT license. Added the Ubuntu libgomp1 dependency to the Dockerfile using the reviewed GCC source version.
- Early unconstrained generation gave contradictory advice on sharing the Kubernetes API address. Granite now rephrases uncertain questions internally for retrieval and selects relevant passages. Only reviewed text is shown, including the complete guide entry. It can still misinterpret questions, miss relevant text or request clarification. No independent accuracy estimate is available.
- Five short, separate CPU process runs during initial prerelease evaluation on sandbox Linux ARM64 took 0.50–0.66 seconds each with peak RSS about 560 MiB. These measurements exclude the first download and extraction. A question may require two calls. Host performance will vary.
- Release build and Linux publish passed, along with 71 isolated groups. Chromium exercised actual model setup, CPU inference, cached reactivation, reload, cancellation, disabling and fallback after removing the model. Inspected phone and desktop views in light and dark themes. The test hosts used isolated data and were stopped. No macOS or x64 execution, nested Docker build or live deployment was performed.

## Preview 20 · Third-party distribution review

- Original code remains 0BSD. [Third-party notices](THIRD-PARTY.md) and the two manifests now ship with framework-dependent publishes and flow into the container. Packaging includes the browser components’ adjacent JavaScript files.
- Verified the 28 locked NuGet packages, browser asset provenance and seven CLI source revisions. The five bundled Linux tools matched the amd64 and arm64 pins and had identical module lists across architectures. Checked 428 module archives against embedded Go checksums and traced kubectl’s 88 dependencies to the Kubernetes source tree. Added source references and license texts, including required third-party attribution contacts. Only three exact reviewed files have email exceptions in the privacy check.
- Inspected both pinned runtime images directly from verified registry layers. Each had 92 OS packages from the same 61 Ubuntu source versions, with terminal utilities already present. Verified all 61 Launchpad pages listed source descriptors and archives. The Dockerfile now checks the package list and avoids unpinned fallback installs.
- Release build, all 70 isolated groups, CLI compatibility including the loopback vSphere simulator, clean Linux arm64 publish, notice checks, privacy and whitespace checks passed. Removing notices or changing tested CLI and package locks or xterm.js failed the check as intended.
- No nested container build, live cluster operation or publication. Inspect final image SBOMs and confirm corresponding source delivery and retention before distribution. This engineering review does not provide legal clearance or update older releases.

## Preview 20 · Ask TCM

- [Ask TCM](ASK-TCM.md) combines a small CPU-trained classifier and text search across 63 workflow topics, 29 shared field descriptions and 25 integration entries. The assistant is read-only and has no external service or new package dependency. The panel, latest draft and last 12 exchanges are held in memory per login.
- Release build and Linux publish succeeded. All 70 isolated check groups passed, along with the privacy and whitespace checks. Chromium verified page reloads, navigation across dashboard sections, DRS context, topic browsing, keyboard dismissal, shared history across tabs, sign-out propagation and a clean new login. The assistant handled a casual acknowledgment and follow-up questions about optional F5 configuration and Kyverno. Inspected desktop and phone layouts in light and dark themes.
- In one local Release run, initialization took 29.2 ms and 90 in-process ranking checks took 13.2 ms total, excluding transport. All 63 title and 27 question regressions passed. Development cross-validation of the ranker returned 146 direct matches, 66 additional suggestions and 41 misses on 253 examples. The previous narrower index had 152 direct, 66 suggested and 35 missed. The vocabulary and ranking were adjusted using those examples. No independent accuracy evaluation has been performed.
- Follow-ups are limited. The assistant retrieves written guidance and does not generate arbitrary answers or diagnose live infrastructure. No live deployment was exercised. The temporary browser hosts were stopped.

## Preview 20 · Placement and DRS cleanup

- [Placement](ENVIRONMENTS.md#placement-and-account-access) now filters deployment destinations by live privileges and the service account’s recorded setup grants. Server checks include worker overrides and direct cluster folders. Independently administered accounts rely on their vCenter privileges. Read-only recovery remains separate.
- Compute choices identify standalone ESXi hosts and vSphere clusters with effective host counts. Preflight distinguishes standalone hosts, inaccessible settings, disabled DRS and missing privileges. The form disables undersized datastores and explains unavailable host separation. Chromium exercised both compute types and datastore selection with synthetic inventory. The loopback simulator checked recorded grants and rejected out-of-scope overrides.

- [Teardown](OPERATIONS.md#drs-rule-cleanup) lists and removes verified TCM anti-affinity rules before deleting VMs. The manager records the compute cluster, UUID, key and exact VM IDs after successful creation. Older and uncertain creation records remain manual. An interrupted removal must be reconciled. A restricted account may need a VMware administrator to remove the rule first.
- Fixed the capacity panel jumping above the viewport when a DRS warning appeared. The Chromium regression reproduced the jump, then verified stable positioning with DRS on and off. Checked named groups and narrow screens.
- The Release build, application checks, privacy scan and loopback VMware simulator passed. The simulator exercised govc creation, identity mismatch rejection and removal. Chromium verified teardown review and cancellation with synthetic records in both themes. No live vCenter changes were made. Avoid concurrent rule edits because govc resolves names at submission.

## Preview 19 · Cluster scaling

- **Deployment details → Maintenance** now supports adding multiple workers to the default group or a named node pool. Administrators can create groups with their own sizing, labels, taints and placement. Each successful join is saved before the next import. Scale-in still requires selecting and confirming each VM. See [maintenance](MAINTENANCE.md).
- [Automatic scale-out](AUTOSCALING.md) is off by default. Administrators can set per-group ceilings and cooldowns. Only sustained, eligible scheduling demand triggers additions. Policies are cleared on manager recovery and for a group after worker removal. No automatic VM deletion.
- Local administrators can transition between one and three control planes with a matching verified etcd snapshot record less than 24 hours old. Both voters must remain online during the two-member transition. Host separation rules restrict scaling and the vSphere CSI driver blocks reduction to one voter. Keep direct recovery access and download the updated talosconfig afterward.
- Release build passed without warnings. All 69 isolated check groups passed, including interrupted imports, verified membership, ambiguous retirement, policy limits and restore behavior. Additional access checks, privacy scan and diff checks passed. Chromium exercised the maintenance workflow, scale-out policy enable/disable, group creation, placement, confirmation, two worker joins and targeted removal review. Inspected light desktop and dark mobile layouts.
- Live vCenter deployment, Talos joins, graceful reset, VM deletion and real Kubernetes scheduling were not exercised. The browser used disposable fixtures. The test host was stopped. Validate on a disposable cluster with independent backups before production use.

## Preview 18 · GitOps, security and GitHub runners

- [Integration delivery](GITOPS-ADOPTION.md) supports direct installation, downloadable YAML, reviewed draft pull requests to GitHub or GHES, and point-in-time verification of Flux or Argo CD ownership. Use **Sync infrastructure across namespaces** on new infrastructure bootstraps. No existing sync was modified.
- [Security review](SECURITY-REVIEW.md) adds read-only posture checks. [Security integrations](SECURITY-INTEGRATIONS.md) documents eleven optional installations, including Falcon, Kyverno, Trivy Operator and Sigstore Policy Controller. Policies, credentials, storage providers and protection coverage still require operator configuration.
- [Runner scale sets](RUNNERS.md) support personal repositories and organizations. The defaults are zero idle and two maximum, without nested Docker. Use trusted workloads and isolate the runner network. [Cilium with Hubble Relay](CILIUM.md) is an explicit lab option. Kubernetes 1.37 is outside the published Cilium 1.20.6 test matrix. Existing clusters get a migration risk check and a parallel migration guide. There is no automatic in-place network replacement.
- The Release build and Linux publish passed. All 66 application checks, the privacy scan, 20 upstream integration candidate checks, 11 pinned security package checks and seven security Helm index digest comparisons passed. Both controller directories rendered with kubectl kustomize. Browser checks covered desktop and mobile security review, the namespace setting, manifest download fidelity, failed verification, direct runner confirmation and credential redaction.
- Kubernetes, GitHub and GHES mutations used test adapters. No real pull request, controller reconciliation, runner registration, workflow execution, network migration, live vCenter deployment or production security enforcement was tested. Export reconstructs catalog settings and reviewed inputs. Reconcile prerequisites in order, including the MetalLB pool after its controller. Argo CD handoff from an existing Helm release requires manual review.

### Network verification · 19 December 2026

The unused hostname `charts.kyverno.io` failed with a proxy CONNECT 502. Remove that policy entry if it was added for this work. The working Kyverno chart index is `https://kyverno.github.io/kyverno/index.yaml`. Direct Kyverno and cert-manager installs use pinned GitHub release manifests. Their chart indexes are optional. All seven [security chart indexes](SECURITY-INTEGRATIONS.md), including SPIRE, returned HTTP 200. The Cilium index and checked documentation endpoints also returned 200.

GitHub asset hosts can return 404 at the root. The official release downloads through `release-assets.githubusercontent.com` succeeded. The anonymous registry challenge at `ghcr.io/v2/` returned the expected 401. Do not infer a failed download from either root response.

## Preview 18 · CrowdStrike Falcon Operator

[Deployment details → Integrations → CrowdStrike Falcon Operator](INTEGRATIONS.md#crowdstrike-falcon-operator) offers optional installation of v1.16.1, release tracking, conflict checks, and ongoing deployment and CRD health checks. No Falcon credentials are collected. Sensor deployment and coverage verification remain with the security team.

The Release build, application checks, privacy scan and official manifest download with SHA-256 and resource validation passed. Isolated tests covered conflicting objects, denied access, readiness failures and redaction. Chromium verified desktop and mobile review layouts, the confirmation gate, cancellation and mobile follow-up commands using synthetic data. No live cluster, CrowdStrike tenant or Talos sensor compatibility test was performed.

## Preview 17 · Independent vCenter setup and cleanup

**vCenter settings → Prepare vCenter, export scripts or verify access** adds read-only setup export and limited-account verification. The review tabs offer copyable and downloadable Bash/govc and PowerCLI programs. These reproduce the reviewed inventory work independently. TCM still uses its own implementation when applying through the wizard. [Operator steps and prerequisites](ACCESS-AND-CONFIGURATION.md#run-setup-independently) cover dry runs, credential prompts, confirmations, verification and cleanup.

- Export requires inventory visibility and a known SSO domain. Create or verify the local user in vSphere before running a script. Cleanup exports still require the privileged TCM review. PowerCLI leaves local SSO removal to the administrator. Independent runs cannot write manager settings, update ownership records or see later deployment changes.
- Verification checks required placement privileges using the service account. It does not prove least privilege. vSphere rejects direct permissions on the compute root pool and standalone host. Setup requires child pools or an existing non-root pool and relies on the compute resource for standalone host visibility.
- Release build, privacy scan, 58 application checks and 14 loopback simulator checks passed. Chromium tested read-only export, clipboard, exact download contents, keyboard navigation, mobile and desktop layouts, service verification, guided setup and cleanup with and without prior ownership records.
- Both script variants ran against isolated TLS vSphere simulators, including repeat setup and cleanup. The PowerCLI test used PowerShell 7.7.1, VMware.VimAutomation.Core 13.5.2, fixture role definitions, synthetic prompts and simulated directory responses. Real SSO directory behavior and production permissions remain lab checks. No live infrastructure changes or cluster deployment were performed.

## Preview 16 · Software sources and cache transfers

[Administration → Software sources](OPERATIONS.md#software-sources-and-cache) adds mirror settings, reachability checks, manual uploads, digest verification and optional S3 caching. Migration previews include per-object sizes, local and approved remote totals, additional space and projected usage. The local limit defaults to 4 GiB with a 1 GiB disk reserve. Moves verify S3 contents before local removal. Restores keep S3 objects. After interruption, preview again to continue.

The Release solution build passed with no warnings or errors. All 57 application checks passed, including low and unknown disk space, exact quota boundaries, stale plans, corrupted readback and protected settings after restart. The first official download run exposed an oversized Intel macOS Argo CD client. After adjusting its size bound, all 40 official downloads matched approved SHA-256 digests. The GitHub workflows have not run remotely.

Chromium exercised the settings and rejected an invalid upload. A real Flux release moved to a loopback HTTPS Moto bucket and back through the UI. A full test cache blocked confirmation until space was freed. A page refresh during restore preserved the result. No production S3 provider, vCenter mutation or cluster deployment was tested. The cache excludes node registry pulls. Local free space can change due to other processes.

## Unreleased · Integration downloads

The OVA client blocked automatic redirects, and the integration installer mistakenly reused that client. GitHub returned a 302 for Flux CD 2.10.2. The separate integration client accepts a single HTTPS release redirect to release-assets.githubusercontent.com and retains SHA-256 verification. The live download returned 383,901 bytes and matched the catalog. The .NET installer check validated the controller manifests using a local renderer without accessing Kubernetes.

All 55 application checks passed, including redirect denial, TLS and HTTP failure classification, digest mismatch and signed URL redaction. Chromium verified the earlier paused download warning and GitOps review, plus the five-node simulated Talos v1.14.7 to v1.14.8 upgrade and rollback. Live installation and upgrades remain operator tests.

## Unreleased · Talos post-reboot checks

The rolling upgrade worker retries unavailable version, schematic and kernel boot ID reads up to six times while a node awaits verification. Identity and health gates remain in force. A five-node fixture recovered from a delayed version on the second control plane and delayed schematic on the first worker with exactly one upgrade per VM. A schematic mismatch paused immediately. Release build and 55 application checks passed. The original live CLI failure was unavailable, so transient startup timing remains a hypothesis. The worker also tolerates a delayed guest address for the pending VM, bounds post-reboot verification to 25 minutes per node per attempt and checks the boot identity again after health checks. Isolated tests covered a changed DHCP lease, cancellation during backoff, resumption without duplicate upgrades and an unexpected second reboot.

## Unreleased · Kubernetes upgrade progress

Maintenance now tracks image preparation, the API server, controller manager, scheduler, kube-proxy configuration, kubelets, manifests and final verification. Background Activity displays the version transition, component and VM as reported. Counts use explicit node confirmations. The worker saves the latest report and records milestones in cluster activity without storing raw process output. The final version still requires independent health and component checks.

The parser follows the pinned talosctl v1.14.8 upgrade output. CLI changes can limit progress reporting. Tests used synthetic CLI events, a real child process for stream handling, isolated SQLite jobs and a five-node browser fixture. A failed final check kept the previous recorded version and resumed verification without reapplying the upgrade. No live Kubernetes upgrade or vCenter changes were performed during verification.

## Unreleased · Talos dashboard and upgrade review

The clickable F1 Summary, F2 Monitor and F3 Resources controls reuse the running dashboard for each node. The resource type list can be scrolled but resource YAML cannot be opened. Page and boundary controls include Follow tail for Summary. Operators choose a single node or the current page before starting clients. Navigation is restricted to nine fixed keys and bound to the signed-in session, cluster, active stream and node index.

A single client with its helper used 79 MiB in Summary and 82 MiB in Monitor. Five Linux ARM64 dashboard clients and their terminal helpers used 165 MiB of proportional memory in Summary and 181 MiB in Monitor, averaging 2.5% and 1.1% of one CPU core respectively over ten seconds each. This is a disconnected loopback baseline. It excludes the manager, browser, live API and log traffic.

**Deployment details → Talos dashboard** opens the real read-only Talos summary and monitor screens for up to six nodes at once. Original and cluster administrators can expand one node or stop the group. The manager limits streams to three groups for up to one hour each. [Hosting requirements](OPERATIONS.md#talos-dashboard) include a pseudo-terminal, streaming HTTP and Talos API access. The browser renderer uses locally bundled xterm.js 6.0.0 verified against the npm release SHA-512.

Chromium reproduced a resize loop in the dashboard grid. At 1400 pixels wide the first panel alternated between 439 and 654 pixels high. Scaling from the untransformed terminal now keeps it at 439 pixels. A separate resize check passed at 350, 660, 1080 and 1400 pixels.

Linux Chromium checks ran five real talosctl clients against an unavailable loopback endpoint and verified error display, all five Monitor screens, expansion, page and boundary controls, stop, single-node restart, rejection of out-of-range controls and cleanup. The endpoint rejected missing antiforgery tokens, altered node addresses and an ordinary member. No healthy live node, macOS pseudo-terminal or container runtime was tested.

**Talos OS** distinguishes recorded and checked versions, the next approved patch and follow-up upgrades. A separate link opens Maintenance with the approved Kubernetes patch selected. Chromium verified navigation from Kubernetes 1.37.0 to review 1.37.1 and simulated Talos v1.14.7 → v1.14.8 with rollback. The manual OCI cache command downloaded the v1.14.7 VMware installer and signature artifacts in the sandbox. A cache still requires a registry mirror accessible to the nodes. The manager does not serve the cache or change node trust.

The Release build, 55 application checks, Chromium deployment and access suites, formatting and privacy scan passed. Published fingerprinted dashboard, terminal and OVA assets returned HTTP 200 and matched their files. No live infrastructure changes were made.

## Unreleased · VMware image recovery

The original administrator can [supply the matching OVA](OPERATIONS.md#recover-a-paused-vmware-image-download) when image verification pauses a deployment or worker addition. The link selects the job’s exact Talos version and required `siderolabs/vmtoolsd-guest-agent` extension. The manager checks size and SHA-256 before atomic cache publication and again on reuse. Upload alone cannot resume the job.

Verified HTTPS for v1.14.6 returned 302 at Image Factory and 200 at the signed asset URL. The 252682240-byte archive matched the existing pin. The .NET client downloaded and verified all three supported releases and reused each offline. A [reviewed rebuild of v1.14.7](Manager/Talos/VERIFICATION.md#rebuilt-v1147-image) required a second exact pin. The original cached archive also passed. Updated diagnostics identify the failing host and distinguish TLS, DNS, proxy and HTTP errors without exposing signed URLs.

Release build and 55 isolated checks passed. Chromium exercised the paused deployment in light and dark themes at desktop and mobile sizes, missing antiforgery token, wrong size, wrong digest, real v1.14.6 upload and explicit retry against simulated infrastructure. No live deployment or vCenter changes were attempted. The original workstation TLS failure did not reproduce in Linux. Browser access alone cannot establish trust in the manager process.

## Preview 15 · Guided vCenter setup and cleanup

### Managed vCenter cleanup

After the last connection is removed, the dashboard hides Deployment details and routes old deployment links to vCenter settings. History is preserved. The removal link is absent on first run and after full cleanup. If outstanding setup records remain without a saved connection, a separate recovery link allows another review.

The cleanup review lists retained infrastructure, its purpose, vSphere navigation, object references and links. Desktop and mobile Chromium checks covered implicit roots, custom parents, and navigation after cleanup with destroyed deployment history. The operator reported successful live cleanup on the previous build. These changes were verified only against the loopback simulator.

The original administrator can open **vCenter settings → Remove managed vCenter environment** after cluster teardown. [Operator steps](ACCESS-AND-CONFIGURATION.md#remove-a-managed-vcenter-environment) cover placement, review and interruption recovery. The wizard checks inventory again before applying, records each removal in the audit log and keeps setup credentials transient. New setup receipts distinguish created and reused resources. Earlier installations require matching live permissions and operator verification of ownership.

Cleanup matches environment folders and sibling pools in the selected datacenter to suggest the original parent folder, compute resource and pool. It also uses saved profiles or recent destroyed deployment records to suggest placement. The review identifies misplaced folders and pools, missing accounts, and missing direct grants. Suggestions never authorize removal. A read-only inventory check confirmed the lab layout. The original error did not record the selected placement or the specific missing grant.

Release build, 55 isolated checks and 13 simulator checks passed. The loopback simulator exercised cleanup followed by recreation, rejected unknown child folders and pools, and preserved reused folders during review. Published Chromium checks covered desktop and mobile layout, required confirmation, profile and connection removal, audit records and the existing replacement flow.

The review shows full folder and pool paths and whether each parent is retained. The protected review includes the paths. Cleanup resolves them again by object ID before revoking access or deleting a container. A loopback test moved the managed root after review and confirmed cleanup refused to delete a descendant. A separate Development folder outside the managed root survived cleanup. Chromium verified the paths and parent labels at desktop and mobile widths.

Cleanup review groups permissions, deletions and retained items. Each permission row shows the matched vCenter User/Group alongside its role and target. The review uses the identity returned by vCenter and formats local UPNs in domain-qualified form. Unverified describes setup ownership. The permission itself was matched during review.

Review now performs a single directory lookup for the service account and rejects use of that account as the temporary administrator. Directory failures include a sanitized diagnostic and log reference. All 55 isolated checks passed, including error redaction. The earlier live SSO failure could not be attributed to a particular cause.

Chromium checked vSphere links in the published manager against loopback inventory. The lab client served its entry page for sample Permissions and Summary links over verified HTTPS. An operator screenshot confirmed authenticated navigation to host permissions. Other client versions remain unverified. Links contain inventory references and the instance UUID, without credentials or session tokens.

Full visibility and exclusive access are necessary. Empty checks and vCenter removal are separate operations. Verify shared SSO identities and linked vCenters separately. Completed steps cannot be rolled back automatically.

### Terminal display and Flux diagnostics

Desktop terminal users can hide the sidebar. Optional wrapping applies to every pane. Chromium verified width, output fidelity, saved preferences, mobile layout and Expand/Restore behavior. Release build, 54 checks and formatting passed. The GitOps health view now identifies namespace transformation conflicts without showing raw controller messages. Offline Kustomize testing reproduced the collision when forcing several Namespace manifests into one namespace. Existing sync settings and live infrastructure were unchanged.

### GitOps terminal inspection

The browser terminal accepts the GitOps panel's read-only kubectl commands, including leading namespace flags, grouped controller workloads and named Flux and Argo CD resources. The GitOps link opens the selected cluster in a new tab. Unavailable targets fall back to local tools with a warning. Chromium exercised the link and ran the pinned kubectl against a loopback Kubernetes API fixture for a named Flux Kustomization. Release build, 54 checks, terminal authorization, formatting and privacy checks passed. No live repository or cluster was queried for this test.

### Background activity

The header checks authorized activity every three seconds. Links open the relevant deployment, integration history or backups. Deployment, maintenance, machine changes, upgrades, rollback, teardown, integrations and GitOps bootstrap use persisted job state. In-progress etcd capture, Litestream maintenance and restore checks use live worker state. Continuous replication and routine probes stay out of the count. Browser-bound actions retain their existing cancellation behavior. A manager restart can pause an interrupted installation for review.

Chromium followed a simulated Flux repository operation across mobile and desktop pages, sign-out, sign-in, direct navigation and pause. Account checks verified assignment filtering and revocation. No live controller installation or repository sync was performed.

### Deployment visibility

Clusters and deployment details now show the layout matching the saved node counts and scheduling policy separately from the environment profile. This describes the current plan, including older deployments, without assuming which preset the operator originally clicked. Active deployments display the current step, VM and IP counts, and an activity link across detail tabs. The indicator respects reduced motion. Import recovery provides a copy control for the VM name and still requires both confirmation checks. Browser checks also verified that copying the cluster name during integration installation and GitOps sync leaves the action disabled until the name is entered.

Release build and 54 isolated checks passed. Chromium exercised the simulated deployment in light and dark themes at desktop and mobile widths, including reduced motion, tab navigation, failed import, VM name copy and paste, recovery and automatic readiness updates.

### OVA import diagnostics and recovery

New imports request structured govc errors and filter known privilege IDs for the UI, logs and support bundle. Administrators can check recent tasks and explicitly requeue a confirmed failed import after checking inventory. Normal retries retain the original adoption guard.

The pinned govc completed a simulator import with structured errors enabled. The recovery check rejected an existing VM. Chromium exercised a simulated rejection through typed confirmation and readiness. Isolated checks covered stale approvals, duplicate submissions, secret preservation and fault redaction. Read-only vCenter event history confirmed two missing privileges on the destination resource pool at the time of import. The VM folder role already had both. New TCM-Compute roles and placement preflight now share the same required pool privileges, including `VirtualMachine.Config.AddNewDisk` and `VirtualMachine.Config.AdvancedConfig`. The simulator regression reproduces the old role during setup and preflight. [Existing roles need a manual update](ACCESS-AND-CONFIGURATION.md#update-an-existing-tcm-compute-role). A single-node lab deployment was reported ready by the operator. The exact recovery path was not independently confirmed.

### Guided vCenter setup

Added attended local SSO account creation, scoped role assignments, editable folder and pool defaults, review, explicit resume and optional handoff with verified connection and environment profiles.

Added endpoint-aware create, keep and replacement choices plus confirmed local removal of unused connections and their profiles. Tests cover legacy bindings, stale reviews, endpoint isolation and profile preservation.

Setup review now reads DRS from the cluster configuration only when creating pools on a cluster. Simulator coverage includes strict property rejection, standalone compute and existing pools. Inventory failures identify the resource and properties without returning raw stderr. Browser checks verify handoff field order at desktop and mobile widths. The original live collector failure remains unconfirmed.

Release build, 54 application checks, formatting and privacy scan passed. The VMware simulator exercised interruption, resume, duplicate prevention, occupied targets and conflicting roles and permissions. Chromium verified the published wizard, mobile review, request forgery protection, member denial and saved profiles. The fixture found neither password nor the temporary username in manager storage or logs.

The simulator does not enforce real effective privileges. Validate SSO policy and inherited access in a disposable vCenter lab before production handoff. Automated tests used isolated fixtures. No live infrastructure was modified during release verification.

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
