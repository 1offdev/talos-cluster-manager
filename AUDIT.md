# Audit and incident review

Sign in as the administrator and open **Audit log**. For a single deployment, use **Deployment details → Diagnostics and audit → Cluster audit log**. The numeric deployment ID remains distinct if a name is reused. Keep separate user accounts. People who share the administrator login appear as the same actor.

## Trace a change

1. Search for the cluster name or numeric ID. Use **From** and **Through** for inclusive UTC dates. Select **Approval** to find a request, the approving account and any scheduled start window.
2. Clear the category filter or select the cluster ID. Follow events in ID order. The newest entry appears first. A request or worker checkpoint establishes intent. Confirm the outcome from the lifecycle transition, deployment activity and the external system.
3. Select an actor to view its events. Account grants, expiry settings, password changes, passkey enrollment and removal, sign-ins, session revocation and protected downloads have separate entries. The random reference in sign-in events matches the prefix shown in **Active sessions**. It cannot authenticate a request.
4. Choose **Export JSON** to save up to 1,000 matching events from the current cursor. Timestamps use Unix seconds. If the export has a non-null `NextBefore`, use it as the `before` query parameter with the same filters at `/audit/export` for the next page. Each export records its own issuance.

## Understand the actors

| Actor | Meaning |
| --- | --- |
| `admin` or account name | Authenticated application identity, including local password, passkey and linked OpenID Connect sign-ins |
| `anonymous:login` | Rejected sign-in with no confirmed identity. Submitted credentials and unverified usernames are excluded. |
| `system:jobs` | SQLite-recorded status transition in the same transaction as the job update. Operator actions can also cause transitions. |
| Other `system:…` entries | Deployment, maintenance, upgrade, rollback, worker, teardown, integration, configuration, notification, snapshot or recovery processing |

Use **Access** to review local group membership, mapping changes and cluster grants. For OpenID Connect sign-ins, **Session** records the local names of matched groups. The manager excludes raw identity provider claims and tokens. Check direct grants and local memberships as well when reconstructing effective permissions.

A download event means the server authorized and prepared the response. Delivery to the client may still fail. A denied configuration request records the requested artifact type. The log does not capture every page view, authorization middleware rejection or external action. Use vCenter tasks, Kubernetes audit logs and provider records to investigate out-of-band changes.

## Retention and protection

The log starts on installation of this feature. SQLite keeps the latest 100,000 entries and prunes every 100 inserts. It shares the manager database and its backup timeline. A restore can rewind history. A host or database administrator can modify local records. Export to independently controlled storage when durable evidence is required.

Audit data includes account names, permissions, VM and cluster identifiers, operational details and some network addresses. Restrict access to the database, exports and backups. Use the separate **Download support bundle** for troubleshooting. It includes tool pins, counts, versions and health summaries while omitting event text, account names, raw logs, credentials, addresses and machine configurations. Review the ZIP before sharing.
