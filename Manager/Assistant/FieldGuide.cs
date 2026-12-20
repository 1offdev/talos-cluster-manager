namespace Manager;

// The forms and local search use the same static guidance. Field values never enter the index.
internal static class FieldGuide
{
    private static HelpTopic Field(string title, string source, string text) =>
        new("field:" + title, title, text, source + " → " + title, "", []);

    public static readonly HelpTopic EnvironmentProfile = Field("Environment profile", "Create cluster",
        "Selecting a profile replaces placement, sizing, topology and worker groups, then checks inventory. You can still override individual settings for this deployment.");
    public static readonly HelpTopic ClusterName = Field("Cluster name", "Create cluster",
        "Used in VM names and Talos configuration. Choose a unique, short DNS-style name. Changing it later requires creating a new cluster.");
    public static readonly HelpTopic ReservedKubernetesVIP = Field("Reserved Kubernetes VIP", "Create cluster",
        "A VIP (virtual IP address) gives clients a stable address for the Kubernetes API on port 6443. One control plane advertises it at a time. Reserve it outside DHCP on the same subnet as the nodes. Each node also needs its own DHCP lease.");
    public static readonly HelpTopic ClusterVMFolder = Field("Cluster VM folder", "Create cluster",
        "This child folder groups the cluster VMs in vCenter. It is created on deployment and retained on teardown. It does not allocate CPU or memory.");
    public static readonly HelpTopic NewChildResourcePool = Field("New child resource pool (optional)", "Create cluster",
        "Creating a child requires Resource.CreatePool on the selected parent. The child must inherit VM assignment, appliance import, new disk and advanced configuration privileges. Check DRS support for clustered hosts. New pools use normal shares, zero reservations and no explicit limits.");
    public static readonly HelpTopic TopologyPreset = Field("Topology preset", "Create cluster",
        "Sets control planes and general workers. Named groups stay in place. Three control planes tolerate one etcd member failure when spread across independent hosts.");
    public static readonly HelpTopic TalosVersion = Field("Talos version", "Create cluster",
        "Select a verified VMware image for this deployment. The newest supported patch is selected by default.");
    public static readonly HelpTopic KubernetesVersion = Field("Kubernetes version", "Create cluster",
        "Select the initial Kubernetes patch release. This does not change existing clusters.");
    public static readonly HelpTopic PodNetwork = Field("Pod network (CNI)", "Create cluster",
        "The network plugin connects pods across nodes. Flannel is the Talos default. Cilium can enforce network policies and Hubble records network flows. Changing plugins later requires a migration.");
    public static readonly HelpTopic ClusterLabels = Field("Cluster labels", "Create cluster",
        "Searchable in this manager only. Separate key=value pairs with commas. Keep secrets out of labels.");
    public static readonly HelpTopic ControlPlaneVCPUs = Field("Control plane vCPUs", "Create cluster",
        "Each control plane runs the API server, scheduler and etcd. Too little CPU can delay API requests and elections.");
    public static readonly HelpTopic ControlPlaneRAM = Field("Control plane RAM (GiB)", "Create cluster",
        "Memory for Kubernetes control services and etcd on each control plane. Memory pressure can disrupt cluster management.");
    public static readonly HelpTopic WorkerVCPUs = Field("Worker vCPUs", "Create cluster",
        "Each general worker runs your workloads. Actual CPU time depends on host contention and the resource pool.");
    public static readonly HelpTopic WorkerRAM = Field("Worker RAM (GiB)", "Create cluster",
        "Memory per worker for pods and system services. Under memory pressure Kubernetes may evict pods.");
    public static readonly HelpTopic DiskPerVM = Field("Disk per VM (GiB)", "Create cluster",
        "One thin-provisioned virtual disk per node stores Talos state, images and local data. Named groups can override this size. Teardown deletes these disks.");
    public static readonly HelpTopic CapacityRequired = Field("Capacity required", "Create cluster",
        "These totals are requested across all VMs. They update as you edit sizing. Preflight checks host and pool headroom and datastore space. It does not reserve capacity.");
    public static readonly HelpTopic VCenterURL = Field("vCenter URL", "vCenter settings",
        "Use the HTTPS address of vCenter Server. Its certificate must cover the exact DNS name or IP address. A saved deployment stays bound to this endpoint.");
    public static readonly HelpTopic Username = Field("Username", "vCenter settings",
        "Use a dedicated vSphere identity with access to the target inventory. Its permissions determine what you can discover, create and remove.");
    public static readonly HelpTopic Password = Field("Password", "vCenter settings",
        "The manager encrypts saved credentials for background work and retries. Rotating this password in vCenter requires updating it here too.");
    public static readonly HelpTopic TrustedCACertificate = Field("Trusted CA certificate (optional)", "vCenter settings",
        "Paste the certificate authority (CA) chain in PEM format for private PKI. This controls trust for vCenter only. Hostname and validity checks still apply. Never paste a private key.");
    public static readonly HelpTopic NetworkApprovedVIPs = Field("Network-approved VIPs", "VIP pool",
        "Reserve a virtual IP address (VIP) for the Kubernetes API on the control-plane network outside DHCP. Optional Gateway and F5 reservations track application traffic addresses separately. Adding it here records that reservation in the manager only. It does not configure DHCP, DNS or vCenter.");
    public static readonly HelpTopic EtcdResponses = Field("etcd responses", "Deployment details → Health",
        "etcd stores Kubernetes state. A majority of voting members must communicate to accept changes. Check agreement before taking a control plane offline.");
    public static readonly HelpTopic PodsReady = Field("Pods ready", "Deployment details → Health",
        "A pod runs one or more containers together. Check workloads for pending pods, failed readiness checks or repeated restarts.");
    public static readonly HelpTopic KubernetesReadiness = Field("Kubernetes readiness", "Deployment details",
        "The manager checks the API at the reserved VIP and matches node roles and internal IPs to the original VMs. Ready means the kubelet reports a healthy node. Workload health and etcd quorum require separate checks.");
    public static readonly HelpTopic WorkerGroup = Field("Worker group", "Deployment details → Maintenance",
        "Also called a node pool. These VMs share hardware and scheduling settings. A vCenter resource pool manages CPU and memory allocation independently.");
    public static readonly HelpTopic WorkersToAdd = Field("Workers to add", "Deployment details → Maintenance",
        "Scale out by adding VMs. To scale in, use Remove worker and select the exact VM to retire.");
    public static readonly HelpTopic NodeLabels = Field("Node labels", "Deployment details → Maintenance",
        "A pod can target a group with a node selector. TCM adds workload=GROUP unless you override it. Separate extra labels with commas.");
    public static readonly HelpTopic NodeTaints = Field("Node taints", "Deployment details → Maintenance",
        "NoSchedule keeps new pods off unless they have a matching toleration. A toleration grants permission. Use a selector to direct pods here.");
    public static readonly HelpTopic Cooldown = Field("Cooldown (minutes)", "Deployment details → Maintenance → Automatic scale-out",
        "Minimum wait between requests for this group. Allow time for a new VM to join and pods to start.");

    internal static readonly HelpTopic[] All =
    [
        EnvironmentProfile, ClusterName, ReservedKubernetesVIP, ClusterVMFolder, NewChildResourcePool,
        TopologyPreset, TalosVersion, KubernetesVersion, PodNetwork, ClusterLabels,
        ControlPlaneVCPUs, ControlPlaneRAM, WorkerVCPUs, WorkerRAM, DiskPerVM,
        CapacityRequired, VCenterURL, Username, Password, TrustedCACertificate,
        NetworkApprovedVIPs, EtcdResponses, PodsReady, KubernetesReadiness, WorkerGroup,
        WorkersToAdd, NodeLabels, NodeTaints, Cooldown,
    ];
}
