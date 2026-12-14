# Cluster monitoring

Open a completed deployment and scroll to **Cluster health**. Select a machine there or from **Machines** to inspect its placement, operating system, current service states and performance. Monitoring is read-only. Every request requires an active administrator session and a completed deployment. No monitoring agent, Metrics Server or additional workload installation is required.

## Reading the dashboard

| Panel | What it checks | What to check when unavailable |
| --- | --- | --- |
| Control planes | Kubernetes Ready condition, role and VM address match | Kubernetes API access on the VIP, node addresses and expected roles |
| etcd | Member responses, leader ID, raft terms, learner flags, applied indexes and reported errors | Talos access on TCP 50000, node health and leader election |
| Client certificates | Expiry dates of the stored talosconfig and kubeconfig client certificates in UTC | Local config readability, certificate-based auth and CLI versions |
| Topology | Verified VM identity, current ESXi host, Kubernetes region and zone labels | vCenter visibility, placement, disk identity and Kubernetes labels |
| Workloads | Pod phase or waiting reason, owner, readiness, restarts and assigned node | Kubernetes permission to list pods across namespaces |
| Events | Most recent 50 matching event summaries from the latest poll | Kubernetes permission to list events across namespaces and API event retention |
| Service logs | On-demand diagnostic summaries of the last 80 lines for a selected system service | Available Talos service names, API access and log retention |

A common etcd leader and term do not prove successful writes. The host distribution warning estimates the effect of losing one ESXi host assuming one voting member per expected control plane. A host is a physical failure domain. Rack, network, power and storage dependencies require independent verification. Kubernetes zone and region labels are reported as supplied by the cluster.

Check certificate warnings within 30 days of expiry. Dates apply to the manager's client credentials only. Neither issuance nor automatic renewal occurs during monitoring. Check the actual expiry time in your original credential before planning rotation.

## Sampling and history

The extended panels poll about 20 seconds after the previous result while open. Tabs share a short-lived sample per deployment. Two cluster probes or log reads can run concurrently. Extended source collection has a 32-second deadline. A failed read retries after 30 seconds. Samples older than a minute are marked stale. Separate dashboard readiness and vCenter lease checks retain their own polling intervals. Events are periodically refreshed snapshots. Events that expire between snapshots can be missed.

Each Kubernetes list is limited to four pages of up to 250 items. Workload and event panels indicate when the cap is reached. Completed pods may no longer be Ready. Missing values and unavailable sources are shown separately from zero observations.

The manager checks the vCenter instance UUID and each VM's identity and placement before sampling. The ESXi host is read from the VM runtime. Machine quick stats include CPU in MHz, active memory, uptime and committed storage. Committed storage includes files associated with the VM and can differ from guest file system use.

The vCenter PerformanceManager supplies aggregate VM counters through `govc metric.sample`. Each poll requests up to 30 real-time intervals per machine. CPU and memory counters are converted from hundredths of a percent. Disk and network show combined throughput in KB/s. Cluster charts average per-VM percentages and sum throughput. A cluster point requires all selected VMs to report the counter in that five-minute bucket.

SQLite stores numerical samples with machine names, deployment IDs and source timestamps. Duplicate timestamps are ignored. Data older than 24 hours is pruned on startup and during history reads. Backups follow the operator's backup policy. Historical charts use five-minute averages for one, six or 24 hours. Periods without an open diagnostics view are backfilled only as far as the next vCenter sample window permits. Long gaps remain blank.

## Privacy and verification

Protected credentials are opened in private temporary directories and removed after each probe. The manager does not query VM guestinfo for these panels. Raw tool output, arbitrary Kubernetes event messages, pod environment variables, annotations and service log messages are excluded from displayed and persisted observations. Log summaries show recognized timestamps, estimated severity and predefined categories only. Use the native administrative tools on a trusted workstation when the underlying diagnostic text is needed.

Run `dotnet run --project Checks` for deterministic source, redaction, retention, failure isolation and cache tests. Local simulator and browser checks use isolated test data. Live Talos service, etcd, Kubernetes and vCenter data were not tested against customer infrastructure.
