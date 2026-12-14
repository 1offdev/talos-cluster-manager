# Disposable lab checklist

Start with a separate installation or an offline copy and a recovery plan. Use a dedicated vCenter folder and a limited service account. Select only infrastructure, DHCP leases and VIPs approved for the lab. Never connect two active managers to the same deployment. Keep production credentials and data out of tests.

## Start without changing infrastructure

1. Back up the stopped manager database and original protection keys. Use [the operations guide](OPERATIONS.md) to start the reviewed build. Verify passkey and password access, proxy origin, trusted CA and **Test connection**.
2. Verify the first administrator can view **Audit log**. Create a temporary member with only View on one cluster. Confirm the member cannot access Users, Backups, Audit log, vCenter settings, other clusters or configuration downloads. Revoke its session. Repeat with a short UTC expiry and check that access ends.
3. Check **Fleet health** for missing observations and drift. Verify that **Diagnostics and audit** produces a ZIP without raw operational details. Confirm backup settings, restore test and recovery kit status. No recorded history before the feature was installed is expected.
4. In **Users → Groups**, grant a temporary group Monitor on one cluster. Verify access for a local member, then disable the group and confirm that direct View access remains. For a linked test account, verify the signed group mapping applies only after provider sign-in. Check **Audit log** for the local group name.

## Console and accessibility

- Review both themes at desktop width and at 200% zoom. Check that the navigation and table headings leave room for the focused control.
- Use Tab to reach **Skip to content**. Open the narrow-screen navigation with Enter, close it with Escape and verify focus returns to the menu button. Switch between **Machines**, **Clusters** and **Deployment details**.
- In a screen reader, confirm the current view, table headings, form help, validation messages and status changes. Check that background refreshes leave keyboard focus in place.

For repeatable checks on Linux, start a fresh `dotnet run --project Checks -- --browser --maintenance` fixture and use its printed temporary path with `python3 Checks/layout.py /path/to/manager-check-example`. Pass a local copy of `axe.min.js` as the second argument to include automated accessibility checks. The fixture requires Chromium, ChromeDriver and Python Selenium. Stop it after the run.

## With permission to change the disposable lab

1. Review the computed placement, VM folder, capacity, resource pool and VIP before deployment. Record the deployment ID. Confirm the actual VM IDs, node addresses, control-plane quorum and Kubernetes Ready count. Save both client configurations outside the manager.
2. Verify standalone access with `talosctl --talosconfig ./talosconfig -n <control-plane-ip> version` and `kubectl --kubeconfig ./kubeconfig get nodes`. Stop the manager and repeat. Check GitOps reconciliation independently if configured.
3. Test a supervised restart during a disposable deployment. Check existing vCenter tasks and audit entries before resuming. Stop if the manager cannot establish ownership or bootstrap status.
4. Test one maintenance operation at a time. Check disruption budgets and spare capacity first. Compare operator approval, worker steps and cluster health. Confirm that managed patch upgrades require reviewed targets. Use [maintenance](MAINTENANCE.md) and [rollback](ROLLBACK.md) guidance.
5. Exercise [manager recovery](BACKUPS.md) in fresh directories with external access isolated. Compare actual VMs before resuming work. Verify a downloaded etcd snapshot offline. Treat live quorum recovery as a separate authorized drill.
6. Review teardown only after backing up data. Check every VM ID, attached disk and external volume. Verify retained resources and audit evidence afterward.

Record the build, platform, expected and observed results, and remaining issues. Keep sensitive inventory and credentials out of public reports.
