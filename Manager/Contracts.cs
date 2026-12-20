namespace Manager;

public record Connection(string Url, string Username, string Password, string CaPem = "")
{
    public override string ToString() => "vCenter connection (redacted)";
}
public record Resource(string Id, string Name)
{
    public long? EffectiveHosts { get; init; }
    public long? FreeGiB { get; init; }
    public bool? CanCreatePool { get; init; }
    public bool? CanEditCluster { get; init; }
}
public record Inventory(Resource[] Datacenters, Resource[] Computes, Resource[] Pools, Resource[] Datastores, Resource[] Networks, Resource[] Folders);
public record Placement(string Datacenter = "", string Compute = "", string Pool = "", string Datastore = "", string Network = "", string Folder = "");
public record WorkerGroup(string Name, int Count, int Cpu, int Ram, int Disk, string? Labels = null, string? Taints = null,
    string? Pool = null, string? Datastore = null, string? Network = null, string? Folder = null, bool SeparateHosts = false);
public record Plan(string Name, string Vip, Placement Placement, int ControlCpu = 2, int ControlRam = 4, int WorkerCpu = 4, int WorkerRam = 8, int Disk = 50, ClusterFolder? Folder = null,
    string? Profile = null, PoolRequest? NewPool = null, string? Labels = null, string? GatewayVip = null,
    string TalosVersion = TalosEngine.Version, string KubernetesVersion = TalosEngine.Kubernetes, bool Imported = false, string? F5Vip = null, UpgradeIntent? Upgrade = null, TalosChange[]? TalosHistory = null,
    int ControlCount = 3, int WorkerCount = 2, bool ScheduleControls = false, WorkerGroup[]? Groups = null, bool SeparateControls = false, string[]? RuleIntents = null,
    MaintenanceIntent? Maintenance = null, MaintenanceWindow? Window = null, string? VCenter = null,
    string? CiliumVersion = null, Guid? CiliumInstall = null, DrsRule[]? OwnedRules = null)
{
    [System.Text.Json.Serialization.JsonIgnore] public int TotalWorkers => WorkerCount + (Groups?.Sum(g => g.Count) ?? 0);
    public WorkerGroup? Group(Node node) => node.Group == null ? null : Groups!.Single(g => g.Name == node.Group);
    public int Cpu(Node node) => node.Control ? ControlCpu : Group(node)?.Cpu ?? WorkerCpu;
    public int Ram(Node node) => node.Control ? ControlRam : Group(node)?.Ram ?? WorkerRam;
    public int DiskSize(Node node) => Group(node)?.Disk ?? Disk;
    public Plan Target() => Folder?.Id is string id ? this with { Placement = Placement with { Folder = id } } : this;
}
public record ClusterFolder(string Name, string? Id = null, bool Occupied = false, bool Creating = false, bool? CreatedByManager = null);
public record Node(string Name, bool Control, string? Id = null, string? Ip = null, bool Removing = false, bool Removed = false, string? DiskIdentity = null, string? Mac = null, string? PreviousIp = null, string? Group = null);
public record Result(int Code, string Output, string Error)
{
    public override string ToString() => $"Tool exit code {Code}";
}
public interface ITools
{
    async Task<Result> RunStreaming(string tool, string[] args, CancellationToken ct, string cwd, int seconds, Func<string, Task> onLine)
    {
        var result = await Run(tool, args, ct, cwd: cwd, seconds: seconds);
        using var reader = new StringReader(result.Output);
        while (reader.ReadLine() is { } line) await onLine(line);
        return result;
    }

    Task<Result> Run(string tool, string[] args, CancellationToken ct, Dictionary<string, string>? env = null, string? cwd = null, int seconds = 120, string? input = null);
}
public class SafeError(string message) : Exception(message);
public interface IVmware
{
    Task<Inventory> Discover(Connection c, Placement p, CancellationToken ct);
    Task<Inventory> DiscoverPlacement(Connection c, Placement p, CancellationToken ct) => Discover(c, p, ct);
    Task<ClusterFolder> Folder(Connection c, Placement parent, string name, CancellationToken ct);
    Task CreateFolder(Connection c, Placement parent, string name, CancellationToken ct);
    Task<bool> CheckDestroy(Connection c, Plan plan, Node node, CancellationToken ct);
    Task Destroy(Connection c, Plan plan, Node node, CancellationToken ct);
    Task Preflight(Connection c, Plan plan, Node[] nodes, CancellationToken ct);
    Task<string?> Find(Connection c, Plan plan, Node node, CancellationToken ct);
    Task<string> Import(Connection c, Plan plan, Node node, string ova, CancellationToken ct);
    Task<string> Configure(Connection c, Plan plan, Node node, string config, CancellationToken ct);
    Task PowerOn(Connection c, Plan plan, Node node, CancellationToken ct);
    Task<string> Address(Connection c, Plan plan, Node node, CancellationToken ct);
}
public interface ITalos
{
    Task<string> Image(CancellationToken ct, string version = TalosEngine.Version);
    Task<string> Secrets(string dir, CancellationToken ct, string version = TalosEngine.Version);
    Task Generate(string dir, Plan plan, string secrets, CancellationToken ct);
    Task WaitForApi(string dir, string ip, CancellationToken ct);
    Task<bool> Bootstrapped(string dir, string ip, CancellationToken ct);
    Task Bootstrap(string dir, string ip, CancellationToken ct);
    Task<string> DiscoverVip(string dir, Plan plan, string[] addresses, CancellationToken ct);
    Task Ready(string dir, Plan plan, Node[] nodes, CancellationToken ct);
}
