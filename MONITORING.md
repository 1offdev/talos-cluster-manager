# Cluster monitoring

Open a completed deployment and select **Health**. Select a machine there or from **Machines** to inspect its placement, operating system, current service states and performance. In **Machines**, selecting a machine name opens its diagnostics in place of the inventory. **Back to machines** restores your filters and returns focus to the row when it still exists. Monitoring is read-only. Dashboard access requires permission to monitor a completed cluster. Reading logs requires separate permission. No monitoring agent, Metrics Server or additional workload installation is required.

## Combined nodes and imports

**Compact** is TCM’s name for three control planes that also accept application workloads, with no separate worker VMs. Talos still configures each as a control plane. Kubernetes has no standard combined role.

**Recovery → Verify and import** recovers VM roles for monitoring and downloads. A fresh import shows **3 control planes · 0 workers**. Restore the manager database with its protection keys to retain the recorded plan.

**Health → Control-plane scheduling** counts uncordoned control planes without a `NoSchedule` or `NoExecute` taint. Unknown means the sample is stale or incomplete. Taints and cordons can change after creation. Pods can tolerate specific taints, and readiness, resource requests and placement rules still matter. To check directly with the cluster’s kubeconfig, run in Bash.

```bash
kubectl get nodes -l node-role.kubernetes.io/control-plane -o custom-columns='NAME:.metadata.name,CORDONED:.spec.unschedulable,TAINTS:.spec.taints'
```

## Reading the dashboard

| Panel | What it checks | What to check when unavailable |
| --- | --- | --- |
| Control planes | Kubernetes Ready condition, role and VM address match | Kubernetes API access on the VIP, node addresses and expected roles |
| etcd | Member responses, leader ID, raft terms, learner flags, applied indexes and reported errors | Talos access on TCP 50000, node health and leader election |
| Client certificates | Expiry dates of the stored talosconfig and kubeconfig client certificates in UTC | Local config readability, certificate-based auth and CLI versions |
| Topology | Verified VM identity, current ESXi host, Kubernetes region and zone labels | vCenter visibility, placement, disk identity and Kubernetes labels |
| Workloads | Pod phase or waiting reason, owner, readiness, restarts and assigned node | Kubernetes permission to list pods across namespaces |
| Events | Most recent 50 matching event summaries from the latest poll | Kubernetes permission to list events across namespaces and API event retention |
| Service logs | Recent or live diagnostic summaries for a selected system service | Available Talos service names, API access and log retention |

A common etcd leader and term do not prove successful writes. The host distribution warning estimates the effect of losing one ESXi host assuming one voting member per expected control plane. A host is a physical failure domain. Rack, network, power and storage dependencies require independent verification. Kubernetes zone and region labels are reported as supplied by the cluster.

Check certificate warnings within 30 days of expiry. Dates apply to the manager's client credentials only. Neither issuance nor automatic renewal occurs during monitoring. Check the actual expiry time in your original credential before planning rotation.

## Sampling and history

With verified tools installed, the manager samples completed deployments in the background every 30 seconds, even without browser sessions. Two deployments can be sampled concurrently. A busy fleet or a slow source can delay samples. The extended panels poll about 20 seconds after the previous result while open. Tabs share a short-lived sample per deployment. Two cluster probes or log reads can run concurrently. Extended source collection has a 32-second deadline. A failed read retries after 30 seconds. Samples older than a minute are marked stale. Separate dashboard readiness and vCenter lease checks retain their own polling intervals. Events are periodically refreshed snapshots. Events that expire between snapshots can be missed.

Each Kubernetes list is limited to four pages of up to 250 items. Workload and event panels indicate when the cap is reached. Completed pods may no longer be Ready. Missing values and unavailable sources are shown separately from zero observations.

The manager checks the vCenter instance UUID and each VM's identity and placement before sampling. The ESXi host is read from the VM runtime. Machine quick stats include CPU in MHz, active memory, uptime and committed storage. Committed storage includes files associated with the VM and can differ from guest file system use.

The vCenter PerformanceManager supplies aggregate VM counters through `govc metric.sample`. Each poll requests up to 30 real-time intervals per machine. CPU and memory counters are converted from hundredths of a percent. Disk and network show combined throughput in KB/s. Cluster charts average per-VM percentages and sum throughput. A cluster point requires all selected VMs to report the counter in that five-minute bucket.

SQLite stores numerical samples with machine names, deployment IDs and source timestamps. Duplicate timestamps are ignored. Data older than 24 hours is pruned on startup and during history reads. Backups follow the operator's backup policy. Historical charts use five-minute averages for one, six or 24 hours. Periods when the manager is offline are backfilled only as far as the next vCenter sample window permits. Long gaps remain blank.

## Notifications, comparison and logs

The local administrator can open **Alerts** and **Configure alerts**. Rules apply to all completed deployments. Select sources, thresholds and the number of consecutive failed checks required. The manager counts each sample once and resets streaks after a three-minute gap. Acknowledgement silences the new-alert indicator for all sessions. A healthy check resolves the condition. Resolved notifications expire after 30 days. The inbox lists up to 150 notifications with unacknowledged open alerts first.

An optional HTTPS webhook sends JSON fields `id`, `cluster`, `rule`, `action` (opened or resolved) and `at`. The URL and optional credentials are encrypted together in SQLite. [Activity notifications](ACTIVITY.md) can also report selected operation outcomes. All seven categories start off. Use a trusted fully qualified DNS endpoint and restrict outbound traffic as appropriate. Redirects are disabled. The manager checks its queue every 15 seconds and retries transient failures twice after 30 and 60 seconds. Deduplicate by the Idempotency-Key header, including after manager restarts. Replacing or removing the endpoint cancels pending deliveries. An in-flight request might still complete.

[Cluster integrations](INTEGRATIONS.md#check-integration-health) reports controller readiness and GitOps reconciliation on completed managed clusters. The integration alert rule covers failures, missing resources and unconfirmed reads. Open the affected cluster to see the individual status and sample time.

Open **Clusters → Compare clusters** with at least two eligible clusters. Select two clusters, optionally filter to differences and check sample timestamps. Health refreshes about every 30 seconds.

For an individual machine, open **Service logs** and choose **Follow service**. Streaming starts with up to 20 recent lines and displays a rolling window of 80 summaries. Bursts can drop older entries. Up to four streams run concurrently for up to five minutes each, with access checks every second. Choose **Stop following** to end a stream early.

## Privacy and verification

Protected credentials are opened in private temporary directories and removed after each probe. The manager does not query VM guestinfo for these panels. Raw tool output, arbitrary Kubernetes event messages, pod environment variables, annotations and service log messages are excluded from displayed and persisted observations. Log summaries show recognized timestamps, estimated severity and predefined categories only. Use the native administrative tools on a trusted workstation when the underlying diagnostic text is needed.

Run `dotnet run --project Checks` for deterministic source, redaction, retention, failure isolation and cache tests. Local simulator and browser checks use isolated test data. Live Talos service, etcd, Kubernetes and vCenter data were not tested against customer infrastructure.

## Fleet health and diagnostics

**Fleet health** compares saved Talos and Kubernetes versions with reviewed patch paths. Imported clusters are read-only. Open a cluster to run the live upgrade preflight. The observed column compares the OS image and kubelet version from each matched node with the recorded plan. Unavailable, stale and incomplete readings cannot confirm a match. Client expiry covers the two downloaded administrative credentials. The summary counts clusters with either credential due within 30 days. The alert threshold is independently configurable.

The manager retains seven days of hourly counts for completed clusters. Select the check counts to see the latest affected hour, the reason for each failed or unknown check, and what to inspect next. Repeated results are grouped with UTC timestamps. Expand a day to inspect another hour. Older records contain totals only, so the manager cannot reconstruct their causes. Select an observed version to compare each VM’s live OS and kubelet (Kubernetes node agent) with the plan. A pass requires a ready API, all expected nodes Ready and consistent etcd membership. Missing evidence is unknown unless a failure was observed. No samples are added for periods when the manager is offline. Historical counts describe checks, not elapsed downtime. Workload, integration, host and service alerts remain separate.

**Deployment details → Diagnostics** links to [audit history and diagnostic downloads](AUDIT.md). The ZIP contains a snapshot of manager and cluster metadata, health counts and alert and activity totals. It omits raw logs, free-form errors and configuration files.

## Notification destinations

The default webhook format is generic JSON. Keep the URL empty on a fresh installation for in-app alerts only. On an existing installation a blank URL retains the saved destination. Use **Disable and remove saved webhook** to disconnect it.

For an optional chat destination, set **Webhook format** and enter the corresponding private HTTPS URL under **Configure alerts**. Slack uses an incoming webhook text message. Microsoft Teams uses an Adaptive Card sent to a compatible Teams Workflows webhook. The receiver must accept the webhook URL directly. The manager does not sign in as a chat user. Use an approved channel because messages include the cluster name, condition, rule, event ID and UTC time. Saving enables delivery of future opens and resolutions. Changing the format cancels pending deliveries. The receiver may still process an in-flight request. Generic JSON, Slack and Teams share a single destination and retry queue.

### Webhook authentication

Choose one method under **Alerts → Configure alerts**. Options include no additional authentication, Bearer, Basic, an API key in `X-API-Key`, up to four allowed custom `X-` headers, HMAC-SHA256 or mutual TLS. For mutual TLS, upload a valid client leaf certificate and matching unencrypted private key as separate PEM files up to 32 KiB each. Server certificate verification stays enabled.

For HMAC, compute SHA-256 HMAC using the UTF-8 secret over the ASCII value of `X-Talos-Timestamp` (Unix seconds), one literal period and the exact request body bytes. Compare `X-Talos-Signature` with `sha256=` followed by the lowercase hex digest using a constant-time comparison. Reject stale timestamps and deduplicate by event ID.

**Test webhook** sends a real test message using the draft settings without saving. Saved secrets stay on the server. Changing the URL or format requires a fresh authentication choice. Replacing credentials cancels pending messages. A request already in flight may finish.
