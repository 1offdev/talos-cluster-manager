# Environment profiles and child pools

In **Create cluster**, choose a datacenter, compute resource, existing pool, datastore, network and parent VM folder. Adjust **Advanced settings** if needed. Open **Save environment profile**, enter a name such as Development and choose **Save new profile**. A VIP is unnecessary for saving a profile.

Choose a saved profile in **Environment profile** to apply inventory IDs, sizes, control-plane scheduling, host separation and worker groups including labels, taints and placement overrides. Legacy profiles use the standard three control planes and two workers. **Refresh inventory** reads the current resources from vCenter. Check any warnings about missing IDs and review all replacement selections before deploying. **Update** replaces the selected profile defaults. Changes affect future selections only. Each job keeps its own settings.

Profiles are scoped to the saved vCenter URL. They exclude credentials, VIPs, cluster names, per-cluster folders and child pool requests. Profiles persist in the manager database. Back up that database and its protection keys together through separate secure storage.

## Optional child resource pool

Leave **New child resource pool** empty to use the existing resource pool. This is the least-privilege choice. To isolate a cluster under a new child pool, use a dedicated parent, verify support for child pools and DRS on the target cluster, and grant the following privileges.

- Grant `Resource.CreatePool` on that parent. Restrict creation rights to this parent.
- Ensure `Resource.AssignVMToPool`, `VApp.Import`, `VirtualMachine.Config.AddNewDisk` and `VirtualMachine.Config.AdvancedConfig` apply to the parent and its new children. The account needs visibility of the child pool, its members and Recent Tasks.

Choose an unused name. Run preflight and confirm creation on the review screen. The child uses normal shares, zero reservations and unlimited CPU and memory within the parent limits. The manager rechecks placement and permissions before importing VMs. Cancellation and teardown retain the pool.

If a worker stops during creation, inspect Recent Tasks. Before retrying, verify the exact parent, pool name, ownership and absence of VMs and nested pools. If no pool exists and all tasks have definitively stopped, an administrator can create the intended empty child manually. Retry checks for the matching child and never repeats an uncertain creation. After recording an ID, the manager rejects replacement pools.
