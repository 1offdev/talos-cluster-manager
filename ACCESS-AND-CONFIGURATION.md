# Access and cluster configuration

## Accounts

Use **Users** under the original administrator account to create or disable members and change per-cluster permissions. Confirm changes with the administrator password. Any permission includes viewing the cluster and activity. Log access also grants monitoring. New clusters start with no member grants.

A member can sign in with a local password. To link OpenID Connect, configure the provider in **Security** and enter the exact, case-sensitive subject claim under **Users**. Verify the issuer and subject with the provider before linking. A link keeps local sign-in available. The administrator's passkeys are separate.

Saving an account invalidates the member's existing session for subsequent operations. Already queued jobs continue. A downloaded kubeconfig or talosconfig grants administrative access outside this application. Disabling an account cannot retrieve or invalidate those copies. Keep grants narrow and protect backups of the manager database, which include account names, password hashes, OIDC identity mappings and assignments.

## Cluster templates

From an administrator's **Deployment details**, choose **Export YAML template**. In **New cluster**, expand **Clone configuration or import a YAML template**. Copy a recorded plan directly or upload an edited template and review the resulting placement, versions and sizing. Both operations reset the cluster name, reserved addresses and requests for a child folder or pool. Reserve a fresh VIP outside DHCP. Deploy only after reviewing the preflight.

Templates contain the vCenter URL when recorded, inventory references, workload labels, taints, versions and topology. Keep them private and keep secrets out of label values. The manager accepts a single talos-manager/v1 YAML document up to 32 KiB. Explicit tags, aliases, anchors, duplicate keys and unknown fields are rejected. The recorded endpoint and inventory IDs must match the selected vCenter. Lifecycle operations, live machine changes, credentials, secret material and installed add-ons are excluded.

## Machine configuration

In **Deployment details** for a completed managed cluster, open **Machine configuration and drift**. Inspect a VM to compare the active and persistent Talos resources with the generated configuration or latest recorded version. This is an on-demand check. It hashes the entire parsed stream, ignoring comments and map ordering. Reordered documents, scalar formatting, upgrades or other Talos defaults can produce differences. The viewer exposes selected document types, role, deployment identity, fingerprint and five scheduling labels. History retains up to 40 encrypted summaries per VM, including acknowledged changes. It does not provide full document restore.

The administrator can add or update a single workload, environment, tier, zone or region label in KubeNodeConfig. Consider scheduling effects before typing the VM name to confirm. Keep external writers idle during this operation. The background worker verifies VM identity and live fingerprints, runs a Talos dry run, requests a no-reboot patch and checks both active and persistent settings. The Talos patch API offers no atomic check against concurrent external writers. Inspect the node after applying. Replacement workers start from generated settings.

If a configuration operation pauses, use **Inspect live configuration**. Resolve any staged changes outside this tool and verify the requested label and the rest of the node configuration. Acknowledge only after establishing the actual outcome. This accepts the observed version and releases the cluster for further operations without sending another patch.

## Isolated checks

Run the standard Checks project for service and CLI coverage. For rendered checks, start separate disposable hosts with `dotnet run --project Checks -- --browser --accounts` or `dotnet run --project Checks -- --browser --machine`. Pass each host's printed temporary directory as the only argument to the corresponding Selenium script in `Checks/accounts.py` or `Checks/machine.py`. Stop the fixture host when finished. These hosts use only test adapters.
