using Manager;

sealed partial class Fixture : ITalosUpgrade, ITalos, IVmware, IImportInspection, INodeInventory, IChildPools
{
    public string Failure = "";
    public bool PlacementChoices, ScaledRecovery;
    public string? ImageCache;
    public readonly Dictionary<string, string> Versions = [];
    public readonly List<string> Upgrades = [];
    public int HealthChecks;
    public int UpgradeDelay;
    public Task<string> Version(string dir, Node node, Node[] nodes, CancellationToken ct)
    {
        if (Failure == "read-retry" && Upgrades.Count == 2 && node.Name == "node-2")
        {
            Failure = "schematic-retry";
            throw new TalosReadUnavailable("Version not available.");
        }
        return Task.FromResult(Versions.GetValueOrDefault(node.Name, "v1.14.7"));
    }
    public Task Healthy(string dir, Plan plan, Node[] nodes, CancellationToken ct)
    {
        HealthChecks++;
        if (Failure == "second-boot" && Upgrades.Count == 1) UnrelatedReboot = true;
        if (Failure == "unhealthy" || Failure == "post" && Upgrades.Count > 0) throw new SafeError("Health failed.");
        return Task.CompletedTask;
    }
    public async Task Upgrade(string dir, Node node, string target, Node[] nodes, CancellationToken ct)
    {
        Upgrades.Add(node.Name);
        if (Failure == "interrupt") await Task.Delay(Timeout.Infinite, ct);
        if (Failure == "staged") throw new TimeoutException("sensitive-value");
        Versions[node.Name] = target;
        if (Failure == "lost") throw new TimeoutException("sensitive-value");
        if (UpgradeDelay != 0) await Task.Delay(UpgradeDelay, ct);
    }
    public int Imports, Bootstraps, Generations;
    private int rejectedImports;
    public bool Membership;
    public readonly Dictionary<string, string> Vms = [];
    public Task<Inventory> Discover(Connection c, Placement p, CancellationToken ct)
    {
        if (c.Username == "invalid") throw new SafeError("vCenter rejected the credentials.");
        if (PlacementChoices)
            return Task.FromResult(new Inventory([new("dc", "Lab")],
                [new("ComputeResource:single", "Edge"), new("ClusterComputeResource:group", "Shared") { EffectiveHosts = 3 }],
                [new("ResourcePool:pool", "Team") { CanCreatePool = !p.Compute.StartsWith("ComputeResource:") }],
                [new("small", "Local (103 GiB free)") { FreeGiB = 103 }, new("store", "Shared (900 GiB free)") { FreeGiB = 900 }],
                [new("net", "DHCP")], [new("folder", "VMs")]));
        return Task.FromResult(new Inventory([new("dc", "Lab")], [new("compute", "Compute")], [new("ResourcePool:pool", "Resources")],
            [new("store", "Datastore")], [new("net", "DHCP")], [new("folder", "VMs")]));
    }
    private bool createdPool;
    public Task<string?> InspectPool(Connection c, Placement p, PoolRequest request, CancellationToken ct)
        => Task.FromResult(createdPool ? "ResourcePool:child" : null);
    public Task CreatePool(Connection c, Placement p, PoolRequest request, CancellationToken ct)
    {
        if (createdPool) throw new Exception("Duplicate child");
        createdPool = true;
        return Task.CompletedTask;
    }
    public Task<Node[]> ReadNodes(Connection c, Plan plan, Node[] nodes, CancellationToken ct) =>
        Task.FromResult(nodes.Select((n, i) =>
        {
            if (Upgrades.Count == 5 && n.Name == "node-5" && Failure is "guest-return" or "guest-stop")
            {
                if (Failure == "guest-return") Failure = "guest-new-ip";
                return n with { Ip = null };
            }
            if (Failure == "guest-new-ip" && n.Name == "node-5") return n with { Ip = "192.0.2.55" };
            if (ScaledRecovery && i == 0 && plan.Vip == "192.0.2.99") n = n with { Ip = "192.0.2.1" };
            var octet = int.TryParse(n.Id?.Split('-').Last(), out var id) ? id : i;
            return n with { Mac = $"02:00:00:00:00:{octet:x2}" };
        }).ToArray());

    public Task<DiscoveredCluster[]> DiscoverClusters(Connection c, Placement scope, CancellationToken ct)
    {
        var plan = new Plan(c.Url == "https://second.example.invalid/" ? "second-recovery" : "recovered", "", scope, Folder: new("demo", "demo-id"), Imported: true);
        if (ScaledRecovery)
        {
            var machines = Enumerable.Range(1, 7).Select(i => new Node("recovered-" + i, i <= 3, "existing-" + i,
                i == 1 ? null : "192.0.2." + i, DiskIdentity: "disk-" + i)).ToArray();
            return Task.FromResult(new DiscoveredCluster[] { new("recovered-12345678", plan with { WorkerCount = 4 },
                machines, OriginalCount: 5, FolderPath: "/Example/vm/Managed/Test/demo") });
        }
        var nodes = Enumerable.Range(1, 5).Select(i => new Node("recovered-" + i, i <= 3, "existing-" + i, "192.0.2." + i, DiskIdentity: "disk-" + i)).ToArray();
        return Task.FromResult(new DiscoveredCluster[] { new("recovered-12345678", plan, nodes) });
    }

    public int CreatedFolders;
    public Task<ClusterFolder> Folder(Connection c, Placement parent, string name, CancellationToken ct) =>
        Task.FromResult(new ClusterFolder(name, name == "Shared" || CreatedFolders > 0 ? "child" : null, name == "Shared" || Vms.Count > 0));
    public Task CreateFolder(Connection c, Placement parent, string name, CancellationToken ct)
    {
        CreatedFolders++;
        if (Failure == "folder") throw new TimeoutException("sensitive-value");
        return Task.CompletedTask;
    }
    public Task<bool> CheckDestroy(Connection c, Plan plan, Node node, CancellationToken ct) =>
        Task.FromResult(Vms.GetValueOrDefault(node.Name) == node.Id);
    public Task Destroy(Connection c, Plan plan, Node node, CancellationToken ct)
    {
        if (!Vms.Remove(node.Name)) throw new Exception("Repeated removal");
        if (Failure == "destroy") throw new TimeoutException("sensitive-value");
        return Task.CompletedTask;
    }
    public List<int> BatchSizes = [];
    public Task Preflight(Connection c, Plan plan, Node[] nodes, CancellationToken ct)
    {
        if (Failure == "batch")
        {
            BatchSizes.Add(nodes.Length);
            if (nodes.Any(n => plan.ForNode(n).Pool != "ResourcePool:build" || plan.Cpu(n) != 8 ||
                plan.Ram(n) != 16 || plan.DiskSize(n) != 100 || plan.Group(n)?.EffectiveLabels()["workload"] != "runner"))
                throw new Exception("Batch lost placement or sizing");
        }
        return Task.CompletedTask;
    }
    public Task<string[]> InspectMissingImport(Connection connection, Plan plan, Node node, CancellationToken ct)
    {
        if (Vms.ContainsKey(node.Name)) throw new SafeError("A matching VM exists.");
        return Task.FromResult(new[] { "VApp.Import" });
    }
    public Task<string?> Find(Connection c, Plan plan, Node node, CancellationToken ct) => Task.FromResult(Vms.GetValueOrDefault(node.Name));
    public async Task<string> Import(Connection c, Plan plan, Node node, string ova, CancellationToken ct)
    {
        Imports++;
        if (Failure == "browser-denial")
        {
            rejectedImports++;
            Failure = "";
            await Task.Delay(5500, ct);
            throw new SafeError("vCenter denied OVA import. Check VApp.Import.");
        }
        if (Failure == "absent") throw new TimeoutException("sensitive-value");
        Vms.Add(node.Name, "vm-" + (Imports - rejectedImports));
        if (Failure == "timeout" || Failure == "batch" && Imports == 7) throw new TimeoutException("sensitive-value");
        if (Failure == "wait") await Task.Delay(Timeout.Infinite, ct);
        if (Failure == "browser")
        {
            Failure = "";
            await Task.Delay(5500, ct);
            throw new SafeError("Import timed out.");
        }
        return Vms[node.Name];
    }
    public Task<string> Configure(Connection c, Plan plan, Node node, string config, CancellationToken ct) => Task.FromResult("disk-" + node.Id);
    public Task PowerOn(Connection c, Plan plan, Node node, CancellationToken ct) => Task.CompletedTask;
    public Task<string> Address(Connection c, Plan plan, Node node, CancellationToken ct) => Task.FromResult("192.0.2." + node.Id!.Split('-')[1]);
    public async Task<string> Image(CancellationToken ct, string version = TalosEngine.Version)
    {
        if (Failure == "browser-ova")
        {
            Failure = "";
            await Task.Delay(5500, ct);
            throw new SafeError("OVA download from assets.factory.talos.dev failed. TLS handshake failed.");
        }
        if (ImageCache != null) await ImageChecks.VerifyCache(ImageCache, false, version);
        return "test.ova";
    }
    public Task<string> Secrets(string dir, CancellationToken ct, string version = TalosEngine.Version) => Task.FromResult("sensitive-value-" + ++Generations);
    public async Task Generate(string dir, Plan plan, string secrets, CancellationToken ct)
    {
        foreach (var file in new[] { "talosconfig", "controlplane.yaml", "worker.yaml" }.Concat((plan.Groups ?? []).Select(g => $"group-{g.Name}.yaml")))
            await File.WriteAllTextAsync(Path.Combine(dir, file), secrets, ct);
    }
    public Task WaitForApi(string dir, string ip, CancellationToken ct) => Task.CompletedTask;
    public Task<bool> Bootstrapped(string dir, string ip, CancellationToken ct) => Task.FromResult(Membership);
    public Task Bootstrap(string dir, string ip, CancellationToken ct)
    {
        Bootstraps++;
        if (ip != "192.0.2.1") throw new Exception("wrong IP");
        if (Failure == "bootstrap") throw new TimeoutException("sensitive-value");
        Membership = true;
        return Task.CompletedTask;
    }
    public Task<string> DiscoverVip(string dir, Plan plan, string[] addresses, CancellationToken ct) =>
        addresses.Length > 0 ? Task.FromResult("192.0.2.99") : throw new SafeError("No control plane");
    public Task Ready(string dir, Plan plan, Node[] nodes, CancellationToken ct) => File.WriteAllTextAsync(Path.Combine(dir, "kubeconfig"), "sensitive-value", ct);
}
