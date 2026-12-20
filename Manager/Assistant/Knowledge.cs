namespace Manager;

// Examples train the local intent classifier. Answers and navigation hints are reviewed text.
internal static class Knowledge
{
    internal static readonly HelpTopic[] Topics =
    [
        new("create", "How do I create a cluster?",
            "Save a tested vCenter connection and add a network-approved address to the VIP pool. In Clusters, start a new cluster, choose a name and VIP, then review placement and sizing. Run preflight and verify the destination and capacity before deploying.",
            "Clusters → New cluster", "create deploy provision new start prerequisites preflight",
            ["How do I get started with TCM?", "Deploy my first Talos cluster", "What do I need before provisioning?", "Where do I run preflight?"]),

        new("vcenter", "How do I connect to vCenter?",
            "Enter the HTTPS origin and dedicated account credentials. Add the issuing CA if needed, then test and save the connection. Infrastructure navigation becomes available after saving. To add another server, choose Add vCenter and select the destination in Clusters.",
            "vCenter settings", "vcenter connect connection settings login infrastructure disabled endpoint save credentials connect vmware",
            ["Why are the infrastructure buttons disabled?", "How do I connect to VMware?", "Can I add a second vCenter?", "Where do I enter vCenter credentials?"]),

        new("service", "How do I prepare a limited service account?",
            "Open the vCenter preparation workflow. Review the proposed account, roles, environment folders and pools with your vCenter administrator. They can apply the layout with temporary credentials or review exported govc or PowerCLI scripts. Verify the limited account before using it for deployments.",
            "vCenter settings → Prepare vCenter", "service account least privilege roles limited permissions govc powercli scripts",
            ["What permissions does TCM need in vSphere?", "Set up a restricted VMware user", "Can my admin review a setup script?", "How do I provision a service account?"]),

        new("tls", "Why did vCenter TLS verification fail?",
            "Check the error reference in Logs. Confirm the hostname or IP matches the certificate, the certificate is current and the manager can reach the endpoint. For a private CA, paste its PEM certificate in Trusted CA certificate. A proxy may present a different certificate. Keep verification enabled.",
            "vCenter settings → Test connection", "tls certificate pem ca trust chain hostname ssl proxy vcenter expired verification failed untrusted certificate",
            ["Why is my vCenter certificate untrusted?", "How do I add a self signed CA?", "What does hostname mismatch mean?", "TLS verification failed in the manager"]),

        new("placement", "Which compute resource should I choose?",
            "Start with an environment profile if one is available. A standalone ESXi host runs every VM on one server. A vSphere cluster can spread VMs across hosts. Choose the destination that owns the assigned pool and can reach the network and datastore. Preflight checks actual capacity.",
            "Create cluster → Placement", "compute resource placement esxi host standalone vsphere inventory destination vm run destination hypervisor",
            ["What is placement?", "Do I choose a host or cluster?", "Which compute resource should I select?", "Where will my VMs run?"]),

        new("pool", "What is a vCenter resource pool?",
            "A resource pool controls CPU and memory allocation when VMs compete for resources. Choose the existing pool assigned to your environment. Leave the optional child pool blank unless an administrator authorizes a new allocation boundary. A Kubernetes worker group is a separate concept.",
            "Create cluster → Placement → Resource pool", "resource pool shares limits reservations cpu memory child vcenter",
            ["Should I create a child resource pool?", "What goes in the resource pool field?", "Is a resource group a folder?", "How do I allocate CPU and memory in vSphere?"]),

        new("folder", "Which VM folder should I use?",
            "In vSphere, look under VMs and Templates. Select the environment folder your administrator assigned as the parent. Leave Cluster VM folder blank to use the cluster name. TCM creates the child if missing and warns about existing contents. Moving a folder manually can block later identity checks.",
            "Create cluster → Placement → Parent VM folder", "vm folder parent path organization subfolder vcenter move",
            ["Where did TCM create my folder?", "Which parent folder should I pick?", "Can I move the cluster to another folder?", "How are VMs organized in vCenter?"]),

        new("storage", "Which datastore should I select?",
            "Choose an authorized datastore accessible to the hosts that will run the VMs. For host separation, check shared access across those hosts. TCM checks the full planned disk sizes even with thin provisioning. Leave free space for growth and overhead. Back up application volumes separately.",
            "Create cluster → Placement → Datastore", "datastore disk space vsan capacity storage shared thin provisioning virtual disk files space volumes",
            ["How much datastore space do I need?", "Why is a datastore disabled?", "Should I use shared vSAN storage?", "Where do the VM disks go?"]),

        new("drs", "Why is host separation unavailable?",
            "VMware Distributed Resource Scheduler (DRS) can keep control planes or workers in a group on different ESXi hosts. Each set needs one eligible host per VM, a DRS-enabled vSphere cluster and Host.Inventory.EditCluster permission. A restricted account may lack this cluster-wide privilege. Mandatory rules can prevent power-on after a host fails.",
            "Create cluster → Advanced settings → Node topology", "drs host separation anti affinity physical hosts disabled permissions placement spread server vmware",
            ["How do I keep VMs on different hosts?", "Why can't I enable host separation?", "What does DRS do?", "How many ESXi servers do I need for anti affinity?"]),

        new("vip", "What is a Kubernetes VIP?",
            "A VIP (virtual IP address) gives clients one stable address for the Kubernetes API. If the cluster has multiple control planes, another can take over that address when one fails. Reserve an IPv4 address outside the DHCP pool on the control-plane network, then add it to the VIP pool. TCM checks known usage only. A failed ping cannot establish availability. Paused and cancelled jobs keep their reservation.",
            "Infrastructure → VIP pool", "vip virtual ip address api reserved available conflict reservation kubernetes static stable reservation IPs",
            ["How do I reserve a Kubernetes VIP?", "How do I add a VIP?", "Why is my reserved address unavailable?", "Can I ping an IP to see if it is free?", "How many stable IPs do I need for the API?"]),

        new("dhcp", "Do node IP addresses need to be static?",
            "DHCP (Dynamic Host Configuration Protocol) automatically assigns each VM its own IP address. Provide enough leases on the selected network and keep the reserved API VIP outside the pool. If discovery stalls, check VM power, network assignment, DHCP and the VMware guest agent. Talos operations use actual node IPs.",
            "Deployment details → Virtual machines", "dhcp node ip leases addresses static discovery network guest",
            ["Do workers need fixed IPs?", "Why is guest IP discovery stuck?", "Can nodes use DHCP?", "Where do node addresses come from?"]),

        new("gateway", "Is the Gateway address different from the Kubernetes VIP?",
            "Yes. The Kubernetes VIP (virtual IP address) serves the API. A Gateway address serves application traffic and an external load balancer may have another address. Reserve distinct addresses only for the roles you need. TCM records those reservations. Configure the Gateway controller, routing, load balancer and health checks separately.",
            "Create cluster → Advanced settings → Software and networking", "gateway ingress traffic application f5 bigip load balancer vip addresses external address routes",
            ["Can I reuse the API address for ingress?", "How many IP addresses should I request?", "What is the optional Gateway VIP for?", "Does TCM configure an F5 virtual server?"]),

        new("topology", "Which cluster layout should I choose?",
            "Standard uses three control planes and two workers. Compact runs workloads on three control planes. Development has one control plane and one worker. Sandbox combines both roles on a single node. A single control plane loses API access during reboots. Combined nodes share capacity with applications.",
            "Create cluster → Advanced settings → Node topology", "topology layout preset sandbox compact standard development combined sizing",
            ["What are the topology presets?", "How do I make a single node lab?", "Can control planes also run applications?", "Which layout should I use for development?"]),

        new("workers", "How do I add or remove workers?",
            "On a completed managed cluster, open Maintenance and choose Add worker. Select a group and enter how many VMs to add. Review capacity and DHCP leases before confirming. To scale in, choose Remove worker and verify the exact VM, workload disruption budgets and storage safety first.",
            "Deployment details → Maintenance → Add worker", "workers nodes scale resize expand add remove capacity vm shrink expand reduce capacity",
            ["Can I expand my cluster?", "How do I add another worker?", "I need more nodes", "How do I scale out?", "How can I shrink the worker count?"]),

        new("autoscaling", "How does automatic scale-out work?",
            "Manual additions work without a policy. For automatic growth, the local administrator sets a ceiling and cooldown for an existing worker group. TCM checks for sustained eligible demand before adding a VM. The policy starts disabled and never removes workers automatically.",
            "Deployment details → Maintenance → Automatic scale-out", "autoscaling automatic scale out cooldown ceiling demand policy pending pods",
            ["Is automatic scaling optional?", "How do I autoscale workers?", "Can TCM add VMs for pending pods?", "Will idle workers disappear automatically?"]),

        new("controls", "Can I change the number of control planes?",
            "The local administrator can move between one and three control planes on eligible managed clusters. Three healthy etcd voters can tolerate one failure. Check a recent verified etcd snapshot, disruption risks and the maintenance prerequisites. Reducing to one loses redundancy and can be blocked by storage or separation rules.",
            "Deployment details → Maintenance", "control planes voters quorum expand reduce redundant etcd availability",
            ["How many voters make a quorum?", "Can I add two control planes?", "Can I go from three controls to one?", "Why use an odd number of control plane nodes?"]),

        new("taints", "How do worker groups, labels and taints work?",
            "A worker group or node pool shares VM sizing, placement and scheduling settings. Labels let workloads select nodes. A taint repels pods without a matching toleration. A toleration allows placement but does not force it. To spread replicas, configure pod anti-affinity or topology spread in the workload.",
            "Create cluster → Advanced settings → Named worker groups", "worker group node pool labels taints tolerations scheduling pods affinity replicas topology pod spread scheduling",
            ["What is a worker group?", "How do I dedicate nodes to runners?", "What does a taint do?", "How do I spread replicas across nodes?"]),

        new("templates", "Can I reuse a cluster configuration?",
            "Select an environment profile for saved placement and sizing, or open Clone configuration or import a YAML template to start from a previous plan. Review the inventory IDs, versions and worker overrides. Choose a new cluster name and an available VIP. Profiles cannot grant permissions.",
            "Create cluster → Clone configuration or import a YAML template", "clone template yaml profile reuse copy environment defaults reuse placement defaults saved environment",
            ["How do I clone a cluster?", "Can I save these settings as a profile?", "Where do I import a YAML template?", "How do I reuse placement?"]),

        new("rename", "Can I rename a cluster?",
            "Choose the permanent name before deploying. TCM uses it in VM names and Talos configuration. Renaming VMs manually can break ownership checks. Use searchable labels at creation to record purpose or team. A different cluster name requires a new deployment.",
            "Create cluster → Cluster name", "rename cluster name naming change search labels",
            ["Can I rename an existing cluster?", "How do I change the cluster name?", "Is the deployment name permanent?", "Can I rename my VMs?"]),

        new("maintenance", "How do I schedule cluster maintenance?",
            "Select an operation on a completed managed cluster. Check backups, spare capacity and disruption budgets. The local administrator can schedule a UTC window. The interval limits when work can start. A running job may continue beyond it. Review Activity after any interruption.",
            "Deployment details → Maintenance", "maintenance reboot schedule window planned downtime",
            ["Can I schedule maintenance for tonight?", "Where do I reboot a node?", "How does a maintenance window work?", "Can a scheduled job run past its end time?"]),

        new("cordon", "What do Cordon and Uncordon do?",
            "Cordon blocks normal scheduling of new pods on a node. Existing pods keep running. Use Drain if you need eligible workloads to leave before maintenance. When the node is healthy, Uncordon makes it available for scheduling again.",
            "Deployment details → Maintenance → Cordon", "cordon uncordon scheduling unschedulable pods disable enable existing pods cordoned",
            ["What does cordon mean?", "How do I stop scheduling on one node?", "How do I uncordon a worker?", "Will cordoning remove existing pods?"]),

        new("drain", "When should I drain a node?",
            "Drain prepares a node for downtime by cordoning it and evicting eligible pods. Check spare capacity, local data and disruption budgets first. DaemonSets are skipped. If evictions stall, resolve the blocker before retrying. Drain leaves the node cordoned until you uncordon it.",
            "Deployment details → Maintenance → Drain", "drain evict eviction disruption budget downtime daemonsets pods",
            ["What does drain mean?", "How can I move workloads off a node?", "Why is eviction blocked?", "What happens after a node drains?"]),

        new("upgrade", "How do I upgrade Talos?",
            "Select Check Talos versions to compare running nodes with the recorded release and patch path offered by TCM. If eligible, review the rolling upgrade, confirm backups and check workload availability before starting. Follow Activity during reboots. Kubernetes has a separate upgrade under Maintenance.",
            "Deployment details → Talos OS", "upgrade talos patch os rolling latest check version",
            ["How do I update Talos?", "Why is there no Talos upgrade button?", "Can I roll out a new OS release?", "Which Talos version is running?"]),

        new("kubernetes", "How do I upgrade Kubernetes?",
            "Choose Upgrade Kubernetes on an eligible managed cluster. Verify backups, registry access and disruption tolerance. TCM checks the supported Talos and Kubernetes combination and runs a dry run before the cluster changes. This updates Kubernetes components and kubelets separately from the Talos OS.",
            "Deployment details → Maintenance → Upgrade Kubernetes", "kubernetes k8s upgrade patch version kubelet api server",
            ["How can I update k8s?", "Does a Kubernetes upgrade change Talos?", "Are Kubernetes and Talos versions tied together?", "Where can I patch the kubelet?"]),

        new("rollback", "Can I roll back a Talos upgrade?",
            "Check Version history and running versions. Review rollback appears only for a supported recorded change with matching VM and boot evidence. Later reboots or ambiguous outcomes can block it. Confirm backups and check workload availability. Rolling back the OS leaves Kubernetes, data and machine configuration unchanged.",
            "Deployment details → Talos OS → Version history", "rollback downgrade undo previous talos os patch",
            ["Can I undo a Talos update?", "How do I go back to a previous OS version?", "Why is rollback missing?", "Will an OS rollback restore my data?"]),

        new("teardown", "What does cluster teardown delete?",
            "Back up workloads and cluster state first. Review VM identities and any DRS rules before confirming. Teardown removes verified managed VMs and eligible TCM-created separation rules. Folders, resource pools and external storage remain. Check external address use before reusing released VIPs. Imported clusters cannot be torn down.",
            "Deployment details → Teardown", "teardown destroy delete remove cluster cleanup vm rule retention",
            ["How do I delete a cluster?", "What is left after teardown?", "Will destroying the cluster remove the resource pool?", "Can I tear down an imported cluster?"]),

        new("retry", "How do I resume a paused deployment?",
            "Read the error and Activity, then compare vCenter Recent Tasks with the recorded VM IDs. Resolve the cause before choosing Retry deployment. An uncertain import needs reconciliation. If a VM is missing, use the failed import review when offered. Never assume a timed-out operation had no effect.",
            "Deployment details → Activity", "retry failed paused deployment resume ambiguous import error",
            ["My deployment failed what now?", "How do I retry a paused import?", "Will retry create duplicate VMs?", "How can I resume deployment?"]),

        new("cancel", "What happens if I cancel or close the browser?",
            "Closing the browser leaves background deployments running. Use the stop or cancel control to prevent further work. A submitted vCenter task may still finish. Check Activity and Recent Tasks. Cancellation keeps existing VMs and reservations. Teardown is a separate confirmed operation.",
            "Deployment details → Activity", "cancel stop deployment jobs background close browser disconnect progress continue background running leave",
            ["Can I close the tab during installation?", "Does cancellation delete VMs?", "How do I stop a deployment?", "Will work continue after I sign out?"]),

        new("recovery", "How do I rediscover an existing cluster?",
            "Search the parent VM folder and all visible subfolders for TCM-marked VMs. For an existing record, open the deployment or use Repair downloads when available. To import for monitoring, supply the original single-cluster talosconfig and review the detected API VIP. Import automatically registers it in the VIP pool. vCenter credentials alone cannot restore management secrets.",
            "Infrastructure → Recovery", "recover rediscover import existing cluster monitoring repair downloads lost discovery reinstall lost rediscovery",
            ["Can I import an existing Talos cluster?", "How do I recover with only vCenter access?", "Why does recovery show my current cluster?", "Can I find clusters after reinstalling TCM?"]),

        new("downloads", "Where can I download kubeconfig and talosconfig?",
            "Open the deployment. Authorized downloads appear at the top when available. kubeconfig grants Kubernetes API access and talosconfig grants Talos access. Store both securely outside TCM. After rotating client credentials, download both again and replace authorized copies.",
            "Deployment details → Overview", "kubeconfig talosconfig downloads client configuration kubectl talosctl rotate download client credentials",
            ["Where is my kubeconfig?", "How do I get the talosconfig file?", "Can I manage nodes without TCM?", "How do I download cluster credentials?"]),

        new("backup", "How do I back up the manager database?",
            "Litestream runs inside the manager deployment without a sidecar. As the local administrator, configure a private S3 destination, test bucket access and enable Litestream streaming. Save, select Sync now and Verify restore. Export the encrypted recovery kit and keep it offline, separate from its passphrase. Back up etcd and workload data independently.",
            "Administration → Backups", "backups backup database sqlite litestream replication s3 bucket streaming sidecar sync retention",
            ["How do I turn on Litestream?", "Where do I configure S3 database backups?", "How can I test a restore?", "Does database replication need a sidecar?"]),

        new("managerrestore", "How do I restore TCM after losing the server?",
            "Stop the original manager. Use a matching build with empty data and key volumes. Follow the recovery instructions with the encrypted kit and passphrase before initial setup. After signing in with the original local administrator password, review paused jobs and disabled accounts, reconnect services and export a fresh kit.",
            "Backups → Disaster recovery", "manager restore disaster recovery kit passphrase server lost volumes bootstrap",
            ["How do I restore the manager from backup?", "Can I recover the database on a fresh machine?", "What is the recovery kit for?", "What if I lose the TCM server?"]),

        new("etcd", "How do I back up etcd?",
            "In Backups, select eligible completed clusters for separate etcd snapshots and save. Use Snapshot etcd now for an additional copy. Verify the file against an independently saved digest. Snapshots capture Kubernetes state. Application volumes require their own backups. Restoring etcd is an operator procedure.",
            "Administration → Backups", "etcd snapshot kubernetes state disaster recovery quorum",
            ["Where can I take an etcd snapshot?", "Does an etcd backup include persistent volumes?", "How do I protect Kubernetes state?", "Can TCM restore etcd automatically?"]),

        new("credentials", "How does TCM protect saved credentials?",
            "Local passwords are hashed. TCM protects vCenter credentials and configuration downloads with its data protection keys. Back up the database and matching keys securely, including applicable OS key storage. Losing keys can make protected records unreadable. Never paste secrets into help or logs.",
            "vCenter settings · Backups", "credentials password secrets encryption keys keychain admin protection",
            ["Where are my passwords stored?", "What happens if I delete the keys folder?", "How are vCenter credentials encrypted?", "Why can't the manager decrypt saved settings?"]),

        new("sso", "How do I configure single sign-on?",
            "Register a confidential OpenID Connect client with the exact callback shown, authorization code flow and PKCE. Use the correct realm or tenant issuer and client secret. Test discovery, then test a full login privately. Preapprove the exact issuer and subject for each account. Keep local administrator access.",
            "Administration → Single sign-on", "sso oauth oidc keycloak issuer subject sub login redirect realm identity",
            ["How do I set up Keycloak?", "Why does SSO login fail after the test passes?", "Where do I configure OAuth?", "Which subject do I use for OpenID Connect?"]),

        new("directory", "How do I search the identity provider for users?",
            "Save the sign-on provider first. Configure a read-only directory connector and test access. Directory access requires separate permissions. A SCIM bearer token is distinct from the sign-in client secret. Confirm the discovered identifier matches the verified sign-in subject before linking an account.",
            "Administration → Users → Set up discovery", "directory scim graph entra search discover users token connector scim graph ldap search connector",
            ["What token do I use for SCIM?", "How do I discover users from Entra?", "Why is directory access denied?", "Does OIDC let me search users?"]),

        new("passkeys", "How do I register a passkey?",
            "Sign in with a local account over HTTPS or localhost. Enter a recognizable device name and your current local password, choose Add passkey and complete browser verification. Test sign-in on the same hostname. Keep a recovery method. SSO-only accounts use their identity provider.",
            "My account → My security", "passkeys passkey webauthn biometrics fingerprint device login touch id face id yubikey authenticator",
            ["How do I save a passkey?", "Can I add a second authenticator?", "Why is passkey registration failing?", "Can I sign in with Touch ID?"]),

        new("users", "How do I give someone access?",
            "The original administrator can add a local or SSO-only account. Assign just the required actions on each cluster and set a UTC expiry for temporary access. Cluster administrator grants all cluster permissions on current and future clusters, including terminal access and teardown. Reserve it for trusted operators.",
            "Administration → Users", "users members accounts permissions access roles administrator invite grant SSO only member account create access grants",
            ["How do I add a user?", "Can I create another admin?", "How can I grant access to one cluster?", "Can I create an SSO only member?"]),

        new("groups", "How do I share permissions across a team?",
            "Create a group, add approved members and grant the required actions on specific clusters. Set expiry times for temporary access. Check both direct and group permissions when removing access. A provider group claim alone cannot admit someone without an approved account.",
            "Administration → Groups", "groups members teams access grants permissions mapping claims role grants",
            ["Can I map identity provider groups?", "How do I give a team read access?", "Why does a member still have access?", "How do group permissions work?"]),

        new("sessions", "How do I end another sign-in session?",
            "Review Active sessions to identify the sign-in method and UTC expiry. Choose End session for one browser or Sign out other sessions to keep only your current one. Administrators can review all accounts in Users. Use the header to sign out here.",
            "My security → Active sessions", "sessions logout revoke devices sign out browser",
            ["How can I sign out other devices?", "Where are my active sessions?", "Can I revoke a login?", "How do I log out?"]),

        new("logs", "How do I troubleshoot a manager error?",
            "Find the short error reference in Logs and check nearby events by time and source. Administrators can export a sanitized support bundle. If locked out, ask the host operator to inspect the manager container output or retained manager log files using the reference.",
            "Administration → Logs", "logs errors reference troubleshooting support bundle diagnostics container failures support diagnostics bundle export",
            ["Where can I see error logs?", "How do I debug a sign in failure?", "What is this error reference for?", "How do I get a support bundle?"]),

        new("audit", "How can I find who changed something?",
            "Filter by deployment, actor and UTC date. Check Approval events for the request, then follow later entries for the worker and outcome. A request alone cannot confirm completion. Compare Activity with the external system and use Export JSON to preserve the matching records.",
            "Administration → Audit log", "audit actor trail actions history approval user export events approved actions trail who changed history actor performed change record",
            ["Who deleted a deployment?", "Where is the audit trail?", "How do I export audit events?", "Can I see who approved this change?"]),

        new("terminal", "How do I use the browser terminal?",
            "The original administrator and cluster administrators can select a target per tab. Choose a cluster for configured read-only Kubernetes, Helm, Talos and VMware queries. Open Help for allowed commands. Use the plus button for another tab or select a split layout. Keep credentials out of commands.",
            "Administration → Terminal", "terminal commands kubectl talosctl govc helm tabs panes split paste blocked govc query cli kubectl read commands",
            ["How do I run kubectl?", "Can I open two terminals?", "Why is a command blocked?", "Where do I query vCenter with govc?"]),

        new("ssh", "Can I SSH into Talos nodes?",
            "Talos uses an authenticated management API instead of an SSH server. For diagnostics, use the Talos dashboard or supported read-only terminal queries. For native administration, keep a protected copy of talosconfig on a trusted workstation and use talosctl with actual node addresses.",
            "Deployment details → Talos dashboard", "ssh shell root console linux node talosctl directly access host",
            ["How do I SSH to a worker?", "What is the root password for Talos?", "Can I open a Linux shell?", "How do I access a node directly?"]),

        new("dashboard", "How do I open the live Talos dashboard?",
            "With node addresses and Talos configuration available, an administrator can select a node or the current page and start dashboards. Use Summary for console messages, Monitor for processes and Resources for resource types. Follow tail resumes scrolling. Stop dashboards to free the clients.",
            "Deployment details → Talos dashboard", "talos dashboard live console f1 f2 f3 monitor resources tail",
            ["Can I see the Talos console?", "How do I start a single dashboard?", "Where is the live node screen?", "How do I follow the console tail?"]),

        new("machines", "Where can I find a node’s IP or VM ID?",
            "Search Machines for the cluster or node. Check the last known address, MAC and vCenter VM ID. Open a machine to review placement and service status. Compare timestamps and current DHCP leases before relying on a previously observed address.",
            "Infrastructure → Machines", "machines node ip address vm id mac placement inventory host running machine details",
            ["What is my node IP?", "Where do I find the VM ID?", "How do I see a machine's MAC?", "Which host is running a node?"]),

        new("health", "How do I investigate an unhealthy cluster?",
            "Open Health on the completed deployment. Check sample times, node readiness, etcd, services, workloads and events. Open an affected machine to inspect services and follow permitted logs. Stale or unavailable data cannot confirm current health.",
            "Deployment details → Health", "health readiness unhealthy status ready services workloads events monitoring stale readings unavailable",
            ["Why are my nodes not ready?", "Where can I check cluster health?", "How do I see failing pods?", "What does a stale reading mean?"]),

        new("fleet", "How do I compare clusters?",
            "Fleet health summarizes observed versions, readiness and credential expiry. Check sample times before drawing conclusions. For a side-by-side view, open Compare clusters in Clusters, select two eligible deployments and filter to differences.",
            "Infrastructure → Fleet health", "fleet compare differences versions across clusters health",
            ["Where do I see all clusters together?", "Can I compare two deployments?", "How can I spot version drift?", "What is fleet health?"]),

        new("alerts", "Where can I see active alerts?",
            "Open Alerts above the infrastructure workspace. Review open issues, affected deployments and failed deliveries. Check the latest scan time, then open the affected cluster to verify the condition. Reading an alert does not fix its cause.",
            "Infrastructure → Alerts", "alerts issues unread warning open failed deliveries",
            ["What are the open issues?", "How can I see warnings?", "Where is the alerts inbox?", "Why do I see an unread count?"]),

        new("notifications", "How do I send alert notifications?",
            "Open Configure alerts to review thresholds and destinations. For a generic webhook, choose the authentication method required by the receiver, such as Bearer, Basic, an API key, HMAC or mutual TLS. Keep server verification enabled and check delivery results.",
            "Alerts → Configure alerts", "notifications slack teams webhook authentication api key thresholds delivery alert thresholds notify webhook teams slack",
            ["Can I send alerts to Slack?", "How do I authenticate a webhook?", "Can Teams receive notifications?", "Where do I configure alert thresholds?"]),

        new("gitops", "How do I bootstrap GitOps?",
            "Install Flux or Argo CD first. Open Bootstrap GitOps, choose the installed controller and provide an HTTPS clone URL ending in .git, branch, directory and target namespace. For private access, use a dedicated read-only repository token. Review the first sync carefully. Reconciliation continues independently of TCM.",
            "Infrastructure → GitOps", "gitops install flux fluxcd argo argocd sync repository token bootstrap branch reconcile",
            ["How do I sync a Git repository?", "Which token does Flux need?", "How do I start with Argo CD?", "Can GitOps run without TCM?"]),

        new("integrations", "How do I install an integration?",
            "As the original administrator, open a completed managed cluster and select a controller. Review prerequisites, permissions and existing resources. Choose direct installation, supply any dedicated credentials and confirm the cluster. Verify the rollout and actual service behavior before relying on it.",
            "Deployment details → Integrations", "integrations controllers install addons helm chart catalog addon rollout controller operator install",
            ["Where can I install add-ons?", "What does Install integration do?", "How do I deploy a controller?", "How can I check an integration rollout?"]),

        new("adoption", "Can I transfer integrations to GitOps?",
            "Choose Export manifests to review YAML or Deploy through GitOps to prepare a draft pull request. Review secrets, ownership and competing controllers before merging. Once Flux or Argo CD reconciles the resources, use Verify GitOps ownership. Keep the bootstrap controller and cluster networking outside their own sync path.",
            "Deployment details → Integrations → Delivery method", "export manifests yaml gitops adoption ownership pull request migrate adopt existing controllers managed git",
            ["Can I move integrations into Git?", "How do I export integration YAML?", "Can Flux adopt installed controllers?", "How do I verify GitOps ownership?"]),

        new("runners", "Can I run GitHub Actions runners?",
            "Use Actions Runner Controller and a runner scale set on a completed managed cluster. Check trusted outbound HTTPS access to GitHub or GHES and registry access. ARC scales runner pods. Adding worker VMs requires a separate policy. Prefer dedicated CI infrastructure and restrict which repositories can run jobs.",
            "Deployment details → Integrations", "github actions runner arc scale sets ci ghes self hosted arc self hosted ghes actions autoscale",
            ["How do I install ARC?", "Can I host GitHub runners at home?", "Can GHES use this cluster?", "Do runner pods autoscale?"]),

        new("security", "How can I review cluster security?",
            "As the original administrator, open Security on a completed managed cluster. Filter to Needs review, examine the evidence and validate intentional exceptions. Refresh checks after remediation. These checks are read-only. Review optional security controllers separately in Integrations.",
            "Deployment details → Security", "security posture review checks rbac encryption hardening findings",
            ["Is my cluster secure?", "Where do I see security findings?", "How do I review RBAC risks?", "Does a security scan change the cluster?"]),

        new("cilium", "Should I choose Cilium or Flannel?",
            "A Container Network Interface (CNI) plugin connects pods to the cluster network. Flannel is the default. Cilium with Hubble Relay is an optional lab configuration for new clusters. Check compatibility and required network ports before choosing it. TCM installs the selected network during bootstrap. Avoid installing a second pod network through GitOps.",
            "Create cluster → Advanced settings → Pod network", "cilium hubble flannel cni networking pod",
            ["What pod network is installed?", "Can I use Cilium?", "How do I enable Hubble?", "Should I change the default CNI?"]),

        new("updates", "What does Software updates check?",
            "Compare the manager and installed tool versions with upstream releases. Enable daily TCM image notifications for administrators to see the latest quick-install image. Apply updates through your deployment system. Upgrade TCM to change the required CLI versions. The catalog shows what TCM can install. Zero recorded installs means this manager has no installation record. Check the cluster for other installations and local prerequisites.",
            "Administration → Software updates", "software updates upstream approved installed versions tools cli catalog installed catalog upstream check tools",
            ["Which tools are installed?", "Why isn't the latest version approved?", "How do I check for software updates?", "Are all catalog entries installed?"]),

        new("sources", "How can I check software downloads?",
            "Check sources tests reachability for pinned files. Fetch and cache verifies a complete download against the pinned digest. If a source is unreachable, check connectivity and TLS from the manager host, then use a configured mirror or upload the matching file.",
            "Administration → Software sources", "sources download mirror check digest sha256 artifact offline artifacts offline download mirror",
            ["Where do I configure a mirror?", "Why did source verification fail?", "How can I test download access?", "Can I supply an offline artifact?"]),

        new("cache", "Can I move the artifact cache to S3?",
            "Review cached files and sizes in Software sources. Configure the destination and preview the transfer before confirming. When moving back to local storage, check free space and leave headroom. Keep the original location available until the destination is verified.",
            "Administration → Software sources", "artifact cache storage migration transfer local s3 disk sizes",
            ["Where are cached images?", "Can I move cache files to S3?", "How do I migrate back to local storage?", "How much cache space is used?"]),

        new("ova", "How do I supply a VMware OVA manually?",
            "Use Download matching OVA on the paused deployment. If using Image Factory manually, select the exact Talos version, VMware amd64 and only the siderolabs/vmtoolsd-guest-agent extension. Leave other customizations unchanged. Upload the matching file and wait for verification before retrying.",
            "Deployment details → Overview", "ova image factory vmware manual download extension vmtoolsd guest agent upload",
            ["What extension do I need for the OVA?", "Can I download the Talos image myself?", "Image Factory download failed", "How do I upload a VMware appliance?"]),

        new("version", "Where is the running TCM version?",
            "Check the footer of the navigation sidebar. A source build can show a revision instead of a release tag. For comparison with available manager releases, open Software updates as an administrator.",
            "Main navigation → Version", "manager version current build release revision tcm",
            ["What version of TCM am I running?", "Where is the build number?", "How do I check the manager release?", "Is this a source build?"]),

        new("proxy", "Can I run TCM behind a reverse proxy?",
            "Use a stable HTTPS origin and enable WebSocket forwarding for Blazor. Restrict forwarded-header trust to your proxy addresses and keep the manager port private. Allow unbuffered streaming for terminal dashboards. Check the public hostname for passkeys and the exact callback for single sign-on.",
            "Deployment guide → Reverse proxy", "reverse proxy nginx traefik https websockets forwarding trusted proxies",
            ["How do I host TCM behind nginx?", "Can I use Traefik?", "Why does Blazor disconnect behind my proxy?", "What are trusted proxies?"]),

        new("firstlogin", "What is the first-run setup token?",
            "A fresh installation creates a one-time token on the manager host. Use the matching Compose or native instructions shown on the setup page from a trusted terminal. The token disappears after administrator creation. Existing installations use their saved accounts.",
            "Sign in → Set up administrator", "setup token first login installation docker compose administrator initial setup first administrator onboarding",
            ["Where do I find the setup token?", "Why is there no setup token file?", "How do I sign in for the first time?", "How do I create the initial administrator?"]),
    ];
}
