# Automatic worker scale-out

Under **Deployment details → Maintenance → Automatic scale-out**, an administrator can authorize TCM to add worker VMs to an existing group. This is off by default. TCM never removes workers automatically.

A **worker group** (also called a node pool) gives similar workloads a common VM size and scheduling rules. For example, Actions Runner Controller can create more runner pods when builds arrive. If Kubernetes lacks space for those pods, TCM can add a VM. TCM checks demand in the background even when the browser is closed. Existing cluster workloads continue independently.

## Enable a policy

1. Choose **Configure scale-out**. Select default workers for pods without a node selector, or a named group for pods whose selector matches its unique `workload` label. A group needs at least one worker and must be outside host separation rules.
2. Set the **maximum** group size. Review the additional CPU, memory, disk and DHCP leases. The cluster limit is 25 VMs including all control planes. Multiple groups share that limit.
3. Choose a **cooldown** of 5–1440 minutes between requests for this group. Allow time for boot and scheduling. Type the cluster name and select **Enable scale-out**.

**Anyone who can create matching pods can trigger VM creation at any time.** Review Kubernetes quotas and vCenter capacity first. Avoid competing VM autoscalers. This approval persists across normal manager restarts and runs outside scheduled maintenance windows.

## What triggers an addition

- About every 45 seconds on idle clusters, TCM samples up to 100 Pending pods across namespaces. An unassigned pod must have been unschedulable for at least two minutes. Two recent checks must find the same pod with a scheduler report of insufficient CPU or memory.
- Requests must fit within 90% of the VM's configured CPU and memory, counting init containers as concurrent. TCM checks selectors and hard taints. A toleration lets a pod use a tainted group. A selector directs it there. For a `runner` group, set the pod's `nodeSelector` to `workload: runner` and add a matching toleration if needed.
- This conservative check skips complex constraints such as affinity, topology spread, persistent volume claims, host ports and extended resources. DaemonSet pods and custom schedulers are excluded. Use manual scale-out for unsupported cases. Kubernetes still decides final placement.
- TCM requests one worker through the normal maintenance queue. Capacity, VM identity and cluster checks still apply. Monitor **Maintenance**, pod readiness and the audit log. If the previous triggering pod remains blocked, inspect its scheduling events before adding more capacity.

**Disable** stops new requests for that group. To change a limit, disable and re-enable with new settings. Use **Stop maintenance** for a queued or running addition and check remaining VMs. A successful **Remove worker** clears the affected group's policy. Restoring the manager from a recovery kit clears all policies and pauses pending operations.
