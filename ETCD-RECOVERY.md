# Recovering Kubernetes from an etcd snapshot

Use the [Talos v1.14 disaster recovery guide](https://docs.siderolabs.com/talos/v1.14/build-and-extend-talos/cluster-operations-and-maintenance/disaster-recovery) with the steps below. Recovery is an operator procedure. The manager does not wipe disks or bootstrap a restore.

## Obtain and validate the file

1. Sign in as the local administrator. Open **Backups → Recover Kubernetes from an etcd snapshot**. Refresh to see recent uploads. Match the original deployment ID, cluster name, API VIP, releases and UTC capture time to independent records.
2. Enter the local administrator password and choose **Verify and download snapshot**. The manager retrieves the object with the saved S3 credentials and checks its size and SHA-256 against the original verified upload before returning bytes. Keep the file on encrypted storage. It contains Kubernetes secrets. Allow scratch space equal to its size. The download limit is 8 GiB.
3. Compare `sha256sum etcd-ID-TIMESTAMP.snapshot` with the displayed digest. On macOS use `shasum -a 256`. Inspect its revision and key count with a compatible `etcdutl snapshot status etcd-ID-TIMESTAMP.snapshot --write-out=table`. Stop on any discrepancy. Hash verification alone cannot establish application consistency.
4. The panel lists up to 50 recent verified copies from the same bucket, prefix, endpoint, region and addressing mode, including prior streams after database recovery. For older, legacy or unrecorded copies, use an authorized S3 client to retrieve the exact recorded object under `PREFIX/STREAM/etcd/ID/` and independently validate provenance and checksum. Never rely on an object name alone.

## Decide whether recovery is necessary

Use a trusted workstation with the original cluster's private talosconfig and kubeconfig. Match current control-plane IPs to VM IDs, disks, MACs and DHCP leases. Use actual node addresses for Talos. Check every reachable control plane separately, substituting its address for IP.

```sh
talosctl --talosconfig ./talosconfig -e IP -n IP etcd members
talosctl --talosconfig ./talosconfig -e IP -n IP service etcd
talosctl --talosconfig ./talosconfig -e IP -n IP get machinetype
```

Prefer restoring quorum. A three-member cluster needs two healthy members. If quorum can return, do not restore an older snapshot. If state is ambiguous, stop and investigate. Preserve any newer retrievable snapshot, original machine configurations, encryption keys and independent workload backups. Quiesce automation and fence failed or replaced machines so an old cluster cannot reappear.

## Recover only after confirmed, irreversible quorum loss

Restoring loses writes after the chosen revision. The snapshot excludes persistent-volume contents. Confirm recovery authorization and an independent backup before destructive work. Use only control-plane type nodes. Re-create failed hardware with the original machine secrets and matching configuration. On each **verified surviving control plane with irrecoverable etcd**, the following operation destroys the EPHEMERAL partition, including local data, and reboots the machine. Never run it against workers or an uncertain target.

```sh
talosctl --talosconfig ./talosconfig -e IP -n IP reset --graceful=false --reboot --system-labels-to-wipe=EPHEMERAL
```

Recheck identities after DHCP renewal. Require every intended control plane's etcd service to report **Preparing**. Choose exactly one verified control-plane address and replace IP and the file name below. Keep the built-in snapshot hash check enabled.

```sh
talosctl --talosconfig ./talosconfig -e IP -n IP bootstrap --recover-from=./etcd-ID-TIMESTAMP.snapshot
```

If the response is lost, inspect the node console, logs and membership. Never replay bootstrap on an uncertain result. Check membership and service health on all control planes and require the expected members before resuming workloads.

```sh
talosctl --talosconfig ./talosconfig -e IP -n IP etcd status
talosctl --talosconfig ./talosconfig -e IP -n IP health
kubectl --kubeconfig ./kubeconfig get --raw=/readyz
kubectl --kubeconfig ./kubeconfig get nodes -o wide
kubectl --kubeconfig ./kubeconfig get pods --all-namespaces
```

Verify the API VIP, node identities, storage, secrets and application data independently. Reconcile any pending manager operations before restarting automation. Take a new verified backup. No live cluster restore was performed in development.
