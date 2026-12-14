# Activity notifications

Sign in as an administrator and open **Alerts → Configure alerts → Activity notifications**. Select the outcomes to track and save the rules. All seven categories start off, including on upgrades with an existing webhook.

The manager records selected outcomes in the same SQLite transaction as each worker status change. **Recent activity** shows up to 50 outcomes from the last 30 days. These events need no acknowledgment and leave the open and unread incident counts unchanged. The failed delivery count covers both activity and alerts.

| Category | Reported outcomes |
| --- | --- |
| Cluster deployments | Completed or paused |
| Maintenance and machine configuration | Completed or paused, including Kubernetes upgrades performed as maintenance |
| Talos upgrades and rollbacks | Completed or paused for each operation |
| Cluster teardown | Recorded VM removal completed or teardown paused |
| Integration installations | Installed or paused, including Flux and Argo CD controllers |
| GitOps sync configuration | Installed or paused for Flux or Argo CD sync resources |
| etcd snapshots | Verified or failed/interrupted |

A pause can follow a stop request. Check current resources before resuming. Cancelling a deployment or discarding unstarted work does not report a successful operation. GitOps installation describes the configuration change. Check the GitOps health view for reconciliation and drift.

## Delivery

Without a destination the selected outcomes stay local. Saving an HTTPS webhook enables delivery of future events to the same protected endpoint used for alerts. JSON includes the cluster name, UTC time, event ID, action `activity` and a fixed rule such as `activity.deployment.completed`. Teardown uses the original cluster name. Slack and Teams use fixed descriptions. Worker messages, identities, paths, repository details, snapshot keys and credentials are excluded from the payload.

Transient errors get up to three attempts with a stable `Idempotency-Key`. Receivers should deduplicate by that key. Clearing a category cancels pending deliveries for it. Changing or removing the destination, credentials or format cancels pending deliveries for all categories. A request already in flight may still arrive.

Restoring a backup removes the saved endpoint and clears the queue. Review the retained category preferences before configuring a new destination. Historical events are never replayed.
