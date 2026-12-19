# Cluster maintenance

Open **Deployment details → Maintenance** on a completed manager-created cluster. Check backups of etcd, application data, configuration files and the manager database. Record the original VM IDs, control-plane IPs, workload disruption budgets and spare capacity. The user must have the corresponding permission on this cluster. Imported clusters remain read-only.

Choose an operation to see its purpose, risks and follow-up checks before confirming. For planned node downtime, **Cordon** blocks new scheduling, **Drain** also evicts eligible pods, and **Uncordon** restores scheduling once the node is healthy. Check spare capacity and disruption budgets first. The managed **Reboot** operation handles draining and restores the previous scheduling state. Open **Talos OS** for an OS patch or rollback. Kubernetes patches appear under **Maintenance**.

## Timing and interruption

The local administrator may select **Schedule a maintenance window** for these operations and for a rolling Talos upgrade. Enter a future UTC start within 90 days and a start interval of 5–1,440 minutes. This controls when the job may start. A running job can extend beyond the interval. The single worker rechecks inventory and prerequisites at execution. An expired start interval pauses for review. Confirming again without selecting a window queues immediate execution.

A browser disconnect leaves the worker running. **Stop maintenance** prevents further commands. An in-flight operation may still finish. Review Activity, VM consoles and vCenter Recent Tasks before confirming recovery. A worker restart pauses interrupted maintenance. Unstarted operations may be cancelled. The manager never automatically cleans up resources left by interruption.

## Nodes and versions

* **Cordon** blocks new scheduling. **Uncordon** restores it. **Drain** leaves the node cordoned. Evictions respect disruption budgets and skip DaemonSets. The manager does not force removal of unmanaged pods or delete local emptyDir data. Resolve blockers before resuming.
* **Reboot** drains one VM, verifies a changed kernel boot ID on the original Kubernetes node, then restores its previous scheduling state. A single control plane will lose API service temporarily. A pending reboot is never issued again automatically. If the boot ID remains unchanged, check the console and Talos events. Complete the reboot independently only after establishing what happened, then resume verification.
* **Upgrade Kubernetes** supports 1.37.0 → 1.37.1. The manager checks the Talos release, API server, kubelets, expected static pods, kube-proxy, etcd and VM identities. A dry run must discover the same control planes and workers. The [Talos upgrade command](https://docs.siderolabs.com/kubernetes-guides/advanced-guides/upgrading-kubernetes) sequences components and kubelets and synchronizes manifests. No forced recreation or pruning is requested. Check registry connectivity and restart tolerance. Recovery from a partial upgrade requires confirmation and allows only the source and target versions. Once application reports success, retries only verify the target.
* **Rotate client credentials** is restricted to the local administrator. The manager uses the original sealed secrets to issue a new Talos client, retrieves a fresh admin kubeconfig from Talos and verifies the cluster before replacing both downloads together. Download both again, update authorized clients and securely retire old copies. The original CA and machine secrets stay in place. Previous certificates remain usable until expiry. A suspected CA compromise requires separate incident response.

## Workers

**Add worker** scales out the default or a named group by one or more VMs. Enter the number to **add**. For example, adding two to three leaves five. Review the per-VM settings, total extra capacity and DHCP leases. The manager checks the entire remaining batch before each import and records each successful join. Cancelling at a later review keeps verified members.

A **worker group** (also called a **node pool**) is a set of Kubernetes worker VMs with the same sizing, placement and scheduling settings. A vCenter **resource pool** governs CPU and memory allocation. Several worker groups can share one resource pool.

The local administrator can select **Create a named group** and optionally override placement. For example, name a group `runner`, use the default `workload=runner` label and give the runner pods a matching node selector. A `workload=runner:NoSchedule` taint keeps new pods without a matching toleration off those nodes. The toleration permits scheduling, while the selector directs pods there. [Automatic scale-out](AUTOSCALING.md) adds VMs when eligible pods cannot fit. GitHub ARC independently scales runner pods.

Scale in one VM at a time. Removing the last worker in a named group drops its definition, and removing any worker disables automatic expansion for that group. Check workloads that use its labels first. A change in VM membership can invalidate a previous Talos rollback.

**Remove worker** drains and permanently destroys the specified VM and its disk. **Replace worker** brings up a new VM using the same group and size and checks readiness before retiring the original. Confirm removal by typing `DELETE` followed by one space and the exact old VM name. Move local data and verify independent persistent-volume backups first. New machines use the current recorded versions and the original cluster secrets. Reapply individual machine edits manually.

Adding and replacement require enough space for the extra VM, including a DHCP lease and room under the 25-machine limit. Host-separated groups and control-plane replacement are excluded. For a failed worker, first fence it in vCenter. Its powered-off VM, disk, original lease, BIOS UUID and corresponding non-ready Kubernetes node must still be identifiable. Resolve storage ownership and remaining regular pods independently. Uncertain ownership blocks replacement.

After an interrupted import, verify the named VM's import task, placement and ownership. Resume only adopts the matching VM. After uncertain deletion, verify the old VM ID and Kubernetes UID and resolve the original request before resuming. The manager never repeats the pending deletion. The committed machine list changes after final checks. During recovery consult Activity for newly acquired VM IDs. Preserve manager database backups after scaling because discovery from VM names alone can report the original machine count.

## Control planes

The control plane runs the Kubernetes API and stores cluster state in **etcd**. A **quorum** is the majority of etcd voters needed to accept changes. Three voters can lose one. During the temporary two-voter stage, both must stay online. Avoid concurrent host or network maintenance. Spread the VMs across ESXi hosts for independent failure protection.

1. As the local administrator, take a verified **etcd snapshot** in **Backups**. The manager requires a matching snapshot record under 24 hours old when work starts. Verify independent access to that backup and back up workload data separately.
2. Choose **Expand control plane to three** to add two VMs using the current release, original secrets and control-plane sizing. Allow two DHCP leases. Talos joins the existing cluster without bootstrapping again.
3. For a lab that can tolerate downtime, **Reduce control plane to one** keeps the first control plane. Review the two VM names carefully. Each is drained, gracefully reset to leave etcd and wipe its system disk, then deleted after shutdown and membership checks. Ensure workloads fit on the survivors. Host-separated control planes and clusters with the vSphere CSI driver cannot shrink.
4. After either change, download the updated **talosconfig**, verify the API VIP and workload readiness, then take fresh cluster and manager backups.

If interrupted, use Activity to identify the current target. The committed inventory stays at its previous size until both steps pass. Check membership on every surviving control plane and inspect vCenter tasks and console power state. Resume checks uncertain imports, resets and deletions without repeating those requests. If a reset did not finish, establish the current voting membership and VM identity before independent recovery. Never force a second removal while quorum is in doubt.

## Verification

Run `dotnet run --project Checks` for isolated scenarios. For browser testing launch `dotnet run --project Checks -- --browser --maintenance` and pass its temporary directory to `python3 Checks/maintenance.py` with Chromium, ChromeDriver and Selenium installed. Only this test host uses synthetic infrastructure. Live operations require credentials, confirmed backups and a separately authorized maintenance window.
