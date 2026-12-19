# Access and cluster configuration

## Prepare vCenter

The original manager administrator opens **vCenter settings → Prepare vCenter, export scripts or verify access**. To keep privileged credentials outside TCM, [run setup independently](#run-setup-independently). To inspect a handoff, choose [Verify an existing service account](#verify-an-existing-service-account).

### Review and apply through TCM

Have the vCenter administrator complete this attended setup in a trusted browser. Only the manager host needs govc. Use the manual account guide for an external directory account, a restricted VM root or a site that disallows local SSO administration.

1. Open the manager over HTTPS or localhost. Verify the vCenter address and CA before entering temporary credentials. The administrator needs local SSO user administration, inventory visibility, role and permission management, and rights to create folders and any requested resource pools.
2. Choose a datacenter, compute resource, parent VM folder and parent resource pool. The environments share the chosen network and datastore.
3. Choose a new local SSO username and edit the layout. The default creates **Talos Managed** with **Development**, **Test** and **Production** subfolders. In the separate compute tree it creates sibling pools such as **Talos-Development**. These use default shares and require DRS on a cluster. Clear the pool option to reuse a selected child pool. The implicit root pool can be a parent but cannot receive direct permissions. [vSphere permission rules](https://developer.broadcom.com/xapis/vsphere-web-services-api/latest/vim.AuthorizationManager.html) also give standalone hosts the permissions of their compute resource. **Save layout as default** stores only layout names and the pool choice.
4. Under **Manager connection**, choose what TCM should do after verification. The wizard detects the endpoint from the URL you entered.
5. Review the roles, targets and handoff. Use a distinct service password, store it securely and type the full service identity to confirm. Setup creates no VMs.

| After verification | Effect in TCM |
|---|---|
| Create connection and profiles | Default for new endpoints. Encrypt the service credentials and create one placement profile per environment. |
| Keep existing connection | Default for saved endpoints. Prepare vCenter and leave the connection and profiles unchanged. For a new endpoint choose **Leave connection unsaved** for a separate handoff. |
| Replace credentials with the service account | Switch an unused connection to the verified service credentials and certificate trust. Preserve the endpoint and all existing profiles. Check that the new account can use their placements. |

For a separate handoff, share the limited credentials through an approved secret manager. The wizard blocks replacement while deployments depend on the endpoint because new folder grants do not establish rights over existing VMs.

The manager processes the privileged username and password during setup without saving them. Decline browser password prompts and keep request bodies out of proxy logs. The page clears credentials after an apply attempt, on exit or after ten minutes of inactivity. vCenter may independently audit administrator actions.

**Check effective access before handoff.** VM rights propagate inside each environment folder, including deletion of any VM placed there. Keep unrelated workloads outside. Compute, network and storage grants apply directly to the selected resources. Check inherited permissions and group membership separately in vCenter.

If interrupted, inspect **Audit log** and vCenter. Completed changes remain. If the service account was created, choose **Resume setup** with its current password and the same layout. Resolve occupied targets, role differences or permission conflicts before continuing. Setup never resets an existing password or automatically removes resources.

### Run setup independently

1. Choose **Export scripts with read-only access**. Use an account that can see the target inventory, including parent folders, pools, hosts, datastore and network. Select the placement, specify the local vCenter SSO domain and choose the service account name and layout. A read-only review cannot confirm directory membership or role definitions.
2. Review **Summary**, then choose **govc** or **PowerCLI**. Download one script. Both implement the same inventory plan. Applying through TCM runs its own operations and can create the account directly via SSO. The standalone scripts do not call TCM, write manager profiles or report results back.
3. Treat the file as sensitive executable infrastructure data. It contains the endpoint, instance UUID, principal, names, IDs, paths and privileges. Review it before running. Keep it out of public repositories. Supply the trusted CA separately. Never disable TLS checks.
4. In **vSphere Client → Administration → Single Sign On → Users and Groups**, create or verify the dedicated local user in the specified domain. Check group memberships, inherited privileges and any other consumers. Use your approved password manager. Neither script needs the service password.
5. Run a dry run on a trusted administrator workstation with full inventory and permission visibility. Stop concurrent changes. Review the results before using the separate apply command. Type the requested confirmation at the prompt. Use only one execution method.

**Bash** requires Python 3.9 or newer and govc 0.56.2 on the executable search path. Trust the issuing CA on the workstation or set `GOVC_TLS_CA_CERTS` to the PEM path. Run from the download directory. To inspect the plan offline without signing in, use the following command.

```bash
bash ./tcm-prepare.sh --plan
```

For a read-only check against vCenter, run the script without arguments.

```bash
bash ./tcm-prepare.sh
```

Only after checking the targets and privileges, apply the setup.

```bash
bash ./tcm-prepare.sh --apply
```

**PowerCLI** requires PowerShell 7.4 or newer, VMware.VimAutomation.Core and a locally trusted vCenter certificate. Run from the download directory. Start with a read-only check.

```powershell
pwsh -NoProfile -File ./tcm-prepare.ps1
```

Only after checking the targets and privileges, apply the setup.

```powershell
pwsh -NoProfile -File ./tcm-prepare.ps1 -Apply
```

An interruption may leave earlier changes in place. Check vCenter tasks, assignments and inventory before retrying. Matching empty resources can be reused. Scripts have no persistent ownership records and cannot roll back changes automatically.

### Verify an existing service account

Sign in to the wizard with the limited account in `svc-name@domain` form. Choose the original parent folder, parent pool, network, datastore and template. TCM resolves each environment under those parents and checks the same effective placement privileges used for guided setup, including VM deletion and power-off. Verification makes no vCenter changes and saves no credentials or profiles. It cannot establish that the account has no additional privileges. Review group membership and unrelated access separately.

After verification, use **vCenter settings** to save the limited connection and configure placement profiles as needed. Keep the original template and execution records for review and future cleanup.

### Update an existing TCM-Compute role

vCenter can check disk creation and advanced configuration against the destination resource pool during appliance import, even when the VM folder already grants both privileges. New setups include these privileges. The wizard leaves existing roles untouched.

1. In **vSphere Client → Administration → Access Control → Roles**, select **TCM-Compute**. Review its assignments. Editing a role changes every assignment. If other accounts or unrelated objects use it, create a separate scoped role for the managed pools instead.
2. Keep **Resource → Assign virtual machine to resource pool** and **vApp → Import**. Under **Virtual machine → Change Configuration**, add **Add new disk** (`VirtualMachine.Config.AddNewDisk`) and **Advanced configuration** (`VirtualMachine.Config.AdvancedConfig`). Labels can vary by release.
3. Verify the service account has all four privileges directly on the destination pool. Leave propagation off for existing pools. Keep the existing VM folder grants.
4. For a paused job, follow the recovery steps below. You can reuse the existing service account, folder and placement profiles.

### Recover a paused OVA import

A cluster folder can exist before the first VM is imported. An empty resource pool alone cannot establish why an import stopped. Keep the original folder and deployment.

1. In vSphere, check **Monitor → Tasks** and **Events** for the target folder and pool at the failure time. Check the failed OVF deployment and search all inventory for the exact VM name. Verify the service account’s effective permissions on the object named in the fault. [ImportVApp](https://developer.broadcom.com/xapis/vsphere-web-services-api/latest/vim.ResourcePool.html#importVApp) checks the folder and pool. [VM creation](https://developer.broadcom.com/xapis/vsphere-web-services-api/latest/vim.Folder.html#createVm) can require extra privileges depending on the appliance.
2. If a matching VM exists, **Retry deployment** checks its identity and placement before adoption. If the task is still active or the outcome is unclear, wait and investigate.
3. If the import definitively failed and no VM remains, the original manager administrator can select **Deployment details → Review failed import**. TCM checks visible inventory and tasks. Recognized privilege IDs from recent failures on this folder or pool are clues and may include unrelated tasks.
4. Resolve the denial first. Confirm the failed task and absent VM independently, type the exact VM name and select **Retry failed import**. TCM repeats the checks and queues the existing deployment with its original secrets. A further ambiguous outcome requires another review.

### Remove a managed vCenter environment

For a clean setup test, **keep the saved connection and permissions in place until cluster teardown finishes**.

1. Wait for every deployment on this vCenter to reach **Destroyed**. Check for external consumers, including other managers and linked vCenters. Stop concurrent inventory changes. vCenter cannot make the empty check and deletion atomic.
2. As the original manager administrator, open **vCenter settings → Remove managed vCenter environment**. Supply temporary vCenter administrator credentials with full visibility and rights to remove the selected resources. Use HTTPS or localhost.
3. Verify the suggested placement. TCM looks for the managed folder and its environment subfolders, then finds the compute resource and parent pool that contain the matching environment pools. Saved profiles or recent destroyed deployments can also supply placement hints. When multiple resources match, select the original parent folder and pool, datastore and network. Enter the original service username and layout. Confirm removal of matching access and select the additional categories you want removed.
4. Check **Existing infrastructure — retained** first. In **VMs and Templates**, vSphere hides the datacenter’s root VM folder (`vm`). In **Hosts and Clusters**, the root pool (`Resources`) is implicit. Their summary links open the owning datacenter or compute cluster. Review access revocations, deletions and retained items separately. Check each full inventory path, object ID and whether the parent is also selected for deletion. Cleanup stops if a reviewed folder or pool path changes. Use **Permissions** to inspect direct assignments or **Summary** to check an inventory object in a new vSphere tab. Sign in to vSphere separately if prompted. Client routes vary by version. If the link opens the home page, verify the object ID manually. New setups record created and reused resources. Older setups require matching direct assignments and an explicit ownership check. Stop if you cannot verify every unverified item. Check that the SSO identity has never been reassigned.
5. Confirm exclusive access, enter the full service identity and select **Remove reviewed items**. Keep the page open. After success, run **Prepare vCenter** again if needed.

Cleanup removes the matching local connection and profiles first. It revokes eligible direct grants before removing selected empty folders and pools, unused custom roles and the dedicated local SSO account. It checks destroyed deployment records for child folders and pools. Unexpected contents block cleanup. It preserves layout defaults, VIPs, deployment history and audit events.

If interrupted, inspect **Audit log** and vCenter tasks before starting a fresh review. If the connection is gone but setup records remain, use **Review remaining vCenter setup resources** in vCenter settings. Completed changes remain. Do not assume that closing the browser cancels an operation already submitted to vCenter.

### Run reviewed cleanup independently

The **govc** and **PowerCLI** tabs on cleanup review use the same selected removals and retained items as the summary. Generating a cleanup plan still requires a privileged review in TCM to check SSO, all direct grants, dependencies and ownership. Independently created resources may lack ownership records. Never approve unverified items without independent evidence.

Download one script and follow the same workstation requirements as setup. Finish teardown and check for any new or unrelated consumers immediately before execution. Scripts cannot check changes in TCM after export. Remove the matching local connection and profiles separately. Keep credentials available for recovery until access has been verified.

Run a dry run from the download directory with your chosen tool.

```bash
bash ./tcm-cleanup.sh
```

```powershell
pwsh -NoProfile -File ./tcm-cleanup.ps1
```

**Destructive step.** Only after verifying the removal list, ownership and exclusive access, run the corresponding command and confirm the requested identity. The govc script can delete a selected SSO account. With PowerCLI, finish any approved account removal manually in vSphere after checking remaining access.

```bash
bash ./tcm-cleanup.sh --apply
```

```powershell
pwsh -NoProfile -File ./tcm-cleanup.ps1 -Apply
```

If cleanup stops, generate a fresh review of remaining resources. Never assume all removals succeeded.

### Remove an unused connection

In **vCenter settings**, select the saved connection and choose **Review removal**. Check the affected profiles and type the full URL to confirm. TCM removes only that connection, its saved credentials, certificate trust and associated placement profiles. Layout defaults, VIPs, audit records and deployment history remain. Removing the last connection returns TCM to initial vCenter setup.

TCM blocks removal for any deployment still bound to the endpoint, including paused, cancelled and imported clusters. Completed teardown history does not block removal. No vCenter objects or accounts are removed. To repeat setup after local removal, use **Resume setup** with the existing service password or choose a new account.

## Accounts

Sign in as the original administrator and open **Users**. Search by username or filter by account status. The directory shows local group memberships. Provider group mappings apply at sign-in. Select **Add user** to create a member or **Edit** to disable an account or change its cluster permissions. Confirm changes with the administrator password. Any permission includes viewing the cluster and activity. Log access also grants monitoring. New clusters start with no member grants.

### Discover users

After saving **Single sign-on**, open **Users → Set up discovery** or **Single sign-on → Configure directory** as the original administrator. OIDC sign-in does not grant directory access. Choose one read-only connector for this issuer, verify the identity mapping, enter the administrator password and select **Test and save**. The test searches for a synthetic username. A successful response verifies access to the endpoint, but cannot prove that the directory identifiers match the signed tokens.

| Connector | Setup | Identity used for sign-in |
|---|---|---|
| Keycloak | In the same realm as the sign-in app, create a separate confidential client with client authentication and service accounts enabled. Disable interactive flows and direct grants on this directory client. Under **Service account roles**, assign the `realm-management` client role `view-users`. Enter the directory client ID and secret. | Default Keycloak user ID matching the exact signed `sub`. Use manual linking with pairwise or custom subjects. |
| SCIM 2.0 | Supply the HTTPS base URL without `/Users` and a read-only bearer token for [SCIM filtering](https://www.rfc-editor.org/rfc/rfc7644#section-3.4.2.2). The directory needs to support GET and `sw` on the chosen search field. | Choose `id` or `externalId` only if it is immutable, unique and matches this client’s signed `sub` exactly. An outbound provisioning service alone does not provide a searchable directory. |
| Microsoft Entra ID | Use the public cloud tenant-specific v2 issuer with a tenant GUID. Register a separate application in that tenant and grant [Microsoft Graph application permission User.Read.All](https://learn.microsoft.com/en-us/graph/api/user-list) with admin consent. Enter its application ID and secret value. | The sign-in app requests `profile` alongside `openid`. The manager checks the signed tenant ID and [object ID](https://learn.microsoft.com/en-us/entra/identity-platform/id-token-claims-reference) against the issuer and Graph result. These links display as `entra-oid:` followed by the object ID. Existing manual links still use the app-specific `sub`. |

Directory credentials are encrypted with the SSO configuration. Requests use the SSO trusted CA settings and never follow redirects. Changing the issuer, sign-in client ID or trusted CA clears the connection. Disabling discovery leaves approved accounts and their links intact.

1. Choose **Users → Discover users**, or open **Discover users** in an existing account editor. Search by username, email, first name or last name. Enter at least two characters. Refine broad searches to narrow the first 20 results.
2. Verify the identity, then select the person. New accounts default to SSO only. Review the suggested username, sign-in method and cluster permissions. Selecting a result does not create an account, change the directory or grant access.
3. Confirm with the administrator password and save. Use a private window to verify sign-in. Avoid linking the same Entra user twice through different identifiers. Ambiguous member matches are denied.

Search events record the connector and field in the audit log. The manager excludes search terms and results from the audit entry. Directory servers may record search filters in their own access logs. This is an on-demand lookup with manual approval. To revoke access immediately, disable the member in the manager.

### Cluster administrators

Only the original manager administrator can assign **Users → Add user or Edit → Cluster administrator**. Confirm with the original administrator password. Existing members keep their current permissions on upgrade. The role works with local and SSO-only accounts.

A cluster administrator has every cluster permission on all current and future clusters, including teardown, downloads of administrative credentials and the [browser terminal](OPERATIONS.md#browser-terminal) with queries across saved vCenters. The original administrator retains manager settings, account management, provisioning and recovery. Individual or group grants cannot grant the terminal. Clearing the role ends the user's sessions. Review remaining direct and group grants separately.

### Member permissions

For temporary access, expand the cluster in **Users** or **Groups**, select permissions and set **Access expires (UTC)** to a future UTC date and time. The deadline covers all permissions in that grant. Blank means no deadline, including for grants carried over from an earlier release. At expiration the manager stops honoring that grant immediately. If no other grant provides access to the cluster, it disappears on the next dashboard refresh. Streaming logs recheck authorization before delivery. Other clusters remain available. To renew access, enter a new future time. To remove the grant, clear every permission including View and save.

Only an administrator can add a user. A valid provider login or group claim alone never creates an account or grants access.

1. Configure the provider in **Administration → Single sign-on**. Keep the local administrator password available for recovery.
2. In **Users → Add user**, choose a manager username for permissions and audit records. Manager usernames ignore case.
3. For SSO, verify the issuer and copy the exact signed `sub` for this client. [OpenID Connect subjects](https://openid.net/specs/openid-connect-core-1_0.html#IDToken) are case-sensitive. Email and display name cannot substitute for the subject.
4. Choose **SSO only** to leave authentication entirely with the provider. Converting a member removes their local password and passkeys and ends existing sessions. If the provider is unavailable, they cannot sign in. To restore local access, clear **SSO only** and set a new password.

Members with local sign-in can register a [passkey](PASSKEYS.md) under **My security** and optionally use a linked SSO identity.

Saving an account signs the member out everywhere. Disabling the account or resetting its password also removes its passkeys. Administrators can explicitly remove all of a member's passkeys without changing the password. The audit log records grant changes and expiration times in UTC. Already queued jobs continue. A downloaded kubeconfig or talosconfig grants administrative access outside this application. Disabling an account cannot retrieve or invalidate those copies. Keep grants narrow and protect backups of the manager database, which include account names, password hashes, OIDC identity mappings and assignments.

## Groups

An administrator can open **Users → Groups** to assign shared permissions. The **Users** editor shows only direct grants. The manager combines direct permissions with grants from every active group. Removing a direct grant leaves group permissions in place. To end all access to a cluster, review both sources. A group cannot make a member a manager administrator.

1. Select **Add group**. Choose a permanent name of up to 48 letters, numbers, dots, underscores or hyphens. Start with a letter or number. Names are stored in lowercase.
2. Choose one membership source for an enabled group. To maintain the list locally, select one or more local users and leave the provider group value blank. To use OpenID Connect, clear the local checkboxes and enter one exact, case-sensitive value from the signed ID token’s `groups` claim. Use at most 256 characters with no leading or trailing spaces.
3. Expand each cluster the group needs, select the minimum permissions and set optional UTC deadlines. Confirm with the current administrator password and save. Local membership changes apply on the next authorization check, including for open sessions.
4. To suspend a group, clear **Group enabled** and save. Existing work continues. After restoring a manager backup with the recovery command, all groups are disabled. Verify membership, grants and provider settings before enabling them.

### Provider groups

First configure **Single sign-on** and link each eligible member to the correct issuer and subject in **Users**. Configure the provider to issue group values in the signed ID token. Only a fresh provider sign-in can establish mapped membership. Password or passkey login still honors direct grants and local groups. A session with mapped membership expires after one hour or at ID token expiry, whichever comes first. An individual grant can expire earlier.

Editing a group invalidates earlier provider matches for that group. Members need to sign in through the provider again. Updating the provider leaves prior mappings inactive until an administrator verifies and saves each group against the new provider. Saving a group with single sign-on off clears its mapping.

External directory changes become visible on the next provider sign-in. For an immediate cutoff, disable the affected group or account in the manager and check all other grants. Review **Audit** for recorded membership and permission changes.

## Cluster templates

From an administrator's **Deployment details**, choose **Overview → Placement and configuration → Export YAML template**. In **New cluster**, expand **Clone configuration or import a YAML template**. Copy a recorded plan directly or upload an edited template and review the resulting placement, versions and sizing. Both operations reset the cluster name, reserved addresses and requests for a child folder or pool. Reserve a fresh VIP outside DHCP. Deploy only after reviewing the preflight.

Templates contain the vCenter URL when recorded, inventory references, workload labels, taints, versions and topology. Keep them private and keep secrets out of label values. The manager accepts a single talos-manager/v1 YAML document up to 32 KiB. Explicit tags, aliases, anchors, duplicate keys and unknown fields are rejected. The recorded endpoint and inventory IDs must match the selected vCenter. Lifecycle operations, live machine changes, credentials, secret material and installed add-ons are excluded.

## Machine configuration

In **Deployment details** for a completed managed cluster, select **Configuration**. Inspect a VM to compare the active and persistent Talos resources with the generated configuration or latest recorded version. This is an on-demand check. It hashes the entire parsed stream, ignoring comments and map ordering. Reordered documents, scalar formatting, upgrades or other Talos defaults can produce differences. The viewer exposes selected document types, role, deployment identity, fingerprint and five scheduling labels. History retains up to 40 encrypted summaries per VM, including acknowledged changes. It does not provide full document restore.

The administrator can add or update a single workload, environment, tier, zone or region label in KubeNodeConfig. Consider scheduling effects before typing the VM name to confirm. Keep external writers idle during this operation. The background worker verifies VM identity and live fingerprints, runs a Talos dry run, requests a no-reboot patch and checks both active and persistent settings. The Talos patch API offers no atomic check against concurrent external writers. Inspect the node after applying. Replacement workers start from generated settings.

If a configuration operation pauses, use **Inspect live configuration**. Resolve any staged changes outside this tool and verify the requested label and the rest of the node configuration. Acknowledge only after establishing the actual outcome. This accepts the observed version and releases the cluster for further operations without sending another patch.

### Roll back scheduling labels

1. As administrator, inspect the chosen VM. Resolve any configuration drift or difference between active and persistent Talos settings before proceeding.
2. Expand **Version history** and select **Review label rollback** on a prior version. The action appears when its editable labels differ from the current VM. Check the version fingerprint and each label. **Remove label** means the selected version lacked that label. Other settings, including control-plane role labels and taints, stay outside the patch.
3. Check workload placement requirements and keep other writers idle. **Cancel rollback** discards the preview. To apply, type `ROLLBACK` followed by a space and the exact VM name, then select **Queue label rollback**.
4. Wait for the worker to verify the result. It resolves the selected version from encrypted history, checks the live fingerprint before and after a Talos dry run and sends one no-reboot patch. It verifies all five label values and checks for unrelated configuration changes. A successful rollback adds a version to history. Inspect the VM again and check workload placement separately in Kubernetes.

If the job pauses, compare the requested history entry with the observed settings and follow the acknowledgment procedure above. Acknowledgment never resends the patch. The audit log records approvals and outcomes by VM and fingerprint. Label values and raw configuration stay out of audit messages. The rollback covers only the five supported labels, with no restoration of certificates, machine secrets, OS releases or arbitrary configuration.

## Isolated checks

Run the standard Checks project for service and CLI coverage. For rendered checks, start separate disposable hosts with `dotnet run --project Checks -- --browser --accounts`, `dotnet run --project Checks -- --browser --access` or `dotnet run --project Checks -- --browser --machine`. Pass each host's printed temporary directory as the only argument to the corresponding Selenium script in `Checks/accounts.py`, `Checks/access.py` or `Checks/machine.py`. Stop the fixture host when finished. These hosts use only test adapters.

## Local passwords and sessions

Open **My security** to review your own sessions. **Active sessions** shows the sign-in method, UTC expiration and a short reference for matching a sign-in to the [audit log](AUDIT.md). Reload to refresh. Administrators can review all accounts under **Users → Active sessions**. Use **End session** to revoke one browser or **Sign out other sessions** to revoke all other sessions on your own account. Use the header to sign out the current browser.

**Change local password** requires your current local password even after a passkey or OpenID Connect login. Use 14–1,024 characters and confirm the new value. This signs your account out everywhere. Existing passkeys and linked identities remain available. An administrative password reset for a member also removes that member’s passkeys. Update protected recovery records when rotating the administrator password. Restoring an older database restores the older password hash.

To exercise session isolation and password rotation, start a fresh `--browser --access` fixture and run `python3 Checks/sessions.py` with its printed temporary directory.
