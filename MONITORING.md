# Cluster monitoring

Open a completed deployment and scroll to **Cluster health**. Select a machine there or from **Machines** to inspect its placement, operating system, current service states and performance. Monitoring is read-only. Dashboard access requires permission to monitor a completed cluster. Reading logs requires separate permission. No monitoring agent, Metrics Server or additional workload installation is required.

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

An optional HTTPS webhook sends JSON fields `id`, `cluster`, `rule`, `action` (opened or resolved) and `at`. The URL is encrypted in SQLite. Use a trusted fully qualified DNS endpoint and restrict outbound traffic as appropriate. Redirects are disabled. The manager checks its queue every 15 seconds and retries transient failures twice after 30 and 60 seconds. Deduplicate by the Idempotency-Key header, including after manager restarts. Replacing or removing the endpoint cancels pending deliveries. An in-flight request might still complete.

Open **Clusters → Compare clusters** with at least two eligible clusters. Select two clusters, optionally filter to differences and check sample timestamps. Health refreshes about every 30 seconds.

For an individual machine, open **Service logs** and choose **Follow service**. Streaming starts with up to 20 recent lines and displays a rolling window of 80 summaries. Bursts can drop older entries. Up to four streams run concurrently for up to five minutes each, with access checks every second. Choose **Stop following** to end a stream early.

## Privacy and verification

Protected credentials are opened in private temporary directories and removed after each probe. The manager does not query VM guestinfo for these panels. Raw tool output, arbitrary Kubernetes event messages, pod environment variables, annotations and service log messages are excluded from displayed and persisted observations. Log summaries show recognized timestamps, estimated severity and predefined categories only. Use the native administrative tools on a trusted workstation when the underlying diagnostic text is needed.

Run `dotnet run --project Checks` for deterministic source, redaction, retention, failure isolation and cache tests. Local simulator and browser checks use isolated test data. Live Talos service, etcd, Kubernetes and vCenter data were not tested against customer infrastructure.
