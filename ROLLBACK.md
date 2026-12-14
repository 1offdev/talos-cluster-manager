# Rolling back a Talos OS patch

This manager supports returning a managed cluster from v1.14.8 to its previous v1.14.7 installation after a recorded rolling upgrade. It leaves Kubernetes versions, persistent data, machine configuration and cluster credentials unchanged. Review application compatibility and have current etcd and workload backups before starting.

## Review and run

1. Open the cluster, choose **Talos OS** and expand **Version history** to see completed changes. **Up to date** compares the recorded release with the newest verified release bundled with this manager. Click **Check Talos versions** for live observations. Expand **Running versions** for per-node results.
2. If eligible, open **Review rollback**. Check the affected machines and their reverse upgrade order. For a paused upgrade, only machines that actually booted into the new release and have matching evidence are candidates. Unchanged machines stay on the original release.
3. Confirm backups and compatibility risks, ensure no concurrent maintenance, and type the exact cluster name. **Start rolling rollback** submits a persistent job. Closing the tab leaves it running. The job stops before the next VM if a check fails. A single control plane causes a Kubernetes API outage during reboot. Review workload placement, disruption budgets and storage quorum even on larger clusters.

## What can be verified

The manager checks original VM and disk identities, network adapters and DHCP addresses against vCenter. It queries the live Talos server versions, the Image Factory schematic and the Linux boot IDs. It requires the post-upgrade boot to match the recorded boot. Missing evidence, later reboots, incompatible releases, unexpected versions and ambiguous pending upgrades block the operation. Older records without these checks cannot establish eligibility.

**The exact fallback installation cannot be confirmed by a read-only Talos 1.14.8 API.** The rollback request has no target or dry-run field. Talos removes the upgrade fallback metadata tag when a node becomes ready. The manager uses the verified upgrade history and current boot to identify a candidate. During the actual request Talos checks the bootloader and attempts to select the previous entry. A missing entry or a different version after reboot pauses the job. Never assume this feature can replace independent backups.

The worker normally requires full Talos, etcd and Kubernetes health. For recovery after an upgrade boots but fails health checks, the first affected node may be NotReady. The API at the VIP must still pass readiness, etcd must report healthy services on every control plane, and every other node must be Ready. All identities and roles must match. The manager checks the Kubernetes UID and kernel boot ID and uses kubectl drain with a five-minute timeout. It ignores DaemonSets, respects disruption budgets and does not force eviction or delete local emptyDir data.

Per VM, the manager records intent before submitting one authenticated talosctl rollback request. It waits up to 15 minutes for the expected OS and a different boot ID, refreshing vCenter DHCP addresses. It checks the Kubernetes boot ID, Ready condition and original UID before restoring scheduling. Every node change must pass full cluster health and version checks before the next drain.

## Recovery

**Stop rollback** stops further work. An in-flight drain, reboot or scheduling change may have taken effect. Restarting an interrupted worker pauses the operation for review. Inspect the activity log, vCenter console, node versions, boot IDs and Kubernetes scheduling state. Compare the actual VM and Kubernetes node identities before taking any manual action.

- If a drain failed before submission, check disruption budgets, storage, workload ownership and spare capacity. After verifying no reboot is pending, restore scheduling if needed before reviewing the job again.
- If the request was submitted, never blindly repeat it. Repeating a rollback can switch the boot entry again. Resolve any missing entry, incorrect boot or cluster health issue using the node console and a separate recovery procedure. The manager requires the expected version and a new boot ID on the pending node before proceeding.
- Once the original node is verified, click **Check Talos versions**, **Review rollback**, then **Resume rolling rollback** after confirming the risks again. An unstarted rollback can be cancelled before drain intent is recorded.
- For unavailable control planes, quorum loss or identity conflicts, restore connectivity and cluster health outside the manager before continuing. No automatic reset, reinstallation or VM deletion occurs.

## Evidence

The implementation was checked against the pinned [Talos rollback command](https://github.com/siderolabs/talos/blob/v1.14.8/cmd/talosctl/cmd/talos/rollback.go), [server handler](https://github.com/siderolabs/talos/blob/v1.14.8/internal/app/machined/internal/server/v1alpha1/v1alpha1_server.go), [fallback metadata lifecycle](https://github.com/siderolabs/talos/blob/v1.14.8/internal/app/machined/pkg/controllers/runtime/drop_upgrade_fallback.go), [GRUB fallback](https://github.com/siderolabs/talos/blob/v1.14.8/internal/app/machined/pkg/runtime/v1alpha1/bootloader/grub/revert.go) and [systemd-boot fallback](https://github.com/siderolabs/talos/blob/v1.14.8/internal/app/machined/pkg/runtime/v1alpha1/bootloader/sdboot/sdboot.go).

Run `dotnet run --project Checks` for isolated adapter and SQLite workflow checks. No live cluster rollback was performed.
