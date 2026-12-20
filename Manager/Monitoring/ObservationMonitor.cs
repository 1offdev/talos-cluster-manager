using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;

namespace Manager;

public sealed record ClusterObservation(DateTime Checked, Readiness? Readiness, HostReport? Hosts,
    PerformancePoint[]? History, EtcdReport? Etcd, TalosService[]? Services, ObservedPod[]? Pods,
    WorkloadEvent[]? Events, KubeMachine[]? Machines, DateTime? TalosExpiry, DateTime? KubernetesExpiry)
{
    public bool Stale => DateTime.UtcNow - Checked > TimeSpan.FromMinutes(1);

    internal string ControlScheduling(Node[] controls)
    {
        if (Stale || controls.Length == 0 || Machines == null) return "Unknown";
        int open = 0;
        foreach (var node in controls)
        {
            var machine = Machines.FirstOrDefault(m => m.Machine == node.Name);
            if (machine?.HasHardTaint == null) return "Unknown";
            if (!machine.Cordoned && !machine.HasHardTaint.Value) open++;
        }
        return $"{open} of {controls.Length} uncordoned without hard taints";
    }
}

public partial class ConsoleService
{
    public async Task<ClusterObservation> ObserveCluster(int id, CancellationToken ct)
    {
        await using var db = await Authorized(id, ClusterAction.Monitor);
        var value = await observations.Read(id, ct);
        await using var check = await Authorized(id, ClusterAction.Monitor);
        return value;
    }

    public async Task<ServiceLine[]> ObserveLog(int id, string machine, string service, CancellationToken ct)
    {
        await using var db = await Authorized(id, ClusterAction.Logs);
        var lines = await observations.Log(id, machine, service, ct);
        await using var check = await Authorized(id, ClusterAction.Logs);
        return lines;
    }
}

public sealed partial class ObservationMonitor(IDbContextFactory<Store> factory, ITools tools, Vault vault,
    Scratch scratch, ClusterMonitor readiness)
{
    private class Slot
    {
        public readonly SemaphoreSlim Gate = new(1);
        public ClusterObservation? Cached;
        public DateTime Updated;
    }

    private readonly ConcurrentDictionary<int, Slot> slots = new();
    private readonly SemaphoreSlim concurrency = new(2);

    private static Task<Job> Load(Store db, int id, CancellationToken ct) => db.Jobs.AsNoTracking()
        .SingleAsync(j => j.Id == id && j.Status == "Complete", ct);

    internal async Task<ClusterObservation> Read(int id, CancellationToken ct)
    {
        var slot = slots.GetOrAdd(id, _ => new());
        await slot.Gate.WaitAsync(ct);
        try
        {
            await using var db = await factory.CreateDbContextAsync(ct);
            var job = await Load(db, id, ct);
            if (slot.Cached != null && slot.Updated == job.Updated &&
                DateTime.UtcNow - slot.Cached.Checked < TimeSpan.FromSeconds(20)) return slot.Cached;
            await concurrency.WaitAsync(ct);
            try
            {
                var admin = await db.Admins.AsNoTracking().SingleAsync(ct);
                var snapshot = await Snapshot(job, admin, db, ct);
                if (!await db.Jobs.AnyAsync(j => j.Id == id && j.Status == "Complete" && j.Updated == job.Updated, ct))
                    throw new SafeError("Deployment changed during observation. Waiting for the next sample.");
                slot.Updated = job.Updated;
                return slot.Cached = snapshot;
            }
            finally { concurrency.Release(); }
        }
        finally { slot.Gate.Release(); }
    }

    private string DirectoryForProbe() => Directory.CreateDirectory(
        Path.Combine(scratch.Root, "talos-job-observe-" + Guid.NewGuid().ToString("N"))).FullName;

    private async Task<bool> WriteConfig(Job job, string dir, string kind, string? sealedValue, CancellationToken ct)
    {
        if (sealedValue == null) return false;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, kind), vault.Open(kind + "-" + job.Id, sealedValue), ct);
            return true;
        }
        catch (System.Security.Cryptography.CryptographicException) { return false; }
    }

    // Isolate each data source. An inaccessible API should not hide healthy peers.
    // No tool output or exception text is propagated into diagnostics or the UI.
    private static async Task<T?> TryRead<T>(Func<Task<T>> read, CancellationToken ct) where T : class
    {
        try { return await read(); }
        catch (Exception) when (!ct.IsCancellationRequested) { return null; }
    }

    private async Task<ClusterObservation> Snapshot(Job job, Admin admin, Store db, CancellationToken ct)
    {
        var dir = DirectoryForProbe();
        try
        {
            var nodes = job.Nodes.Where(n => !n.Removed && !n.Removing).ToArray();
            bool kube = await WriteConfig(job, dir, "kubeconfig", job.Kubeconfig, ct);
            bool talos = await WriteConfig(job, dir, "talosconfig", job.Talosconfig, ct);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromSeconds(32));
            var token = limit.Token;
            var api = TryRead(async () => await readiness.Read(job.Id, token)
                ?? throw new SafeError("Kubernetes readiness unavailable."), ct);
            var hosts = TryRead(() => new Vmware(tools).MonitorHosts(vault.Read(admin, job.Plan.VCenter), job.Plan, nodes, token), ct);
            var services = TryRead(() => LoadTalos(dir, nodes, talos, token), ct);
            var workloads = TryRead(() => LoadKube(dir, job.Vip, nodes, kube, token), ct);
            var expiry = TryRead(() => Certificates(dir, talos, kube, token), ct);
            await Task.WhenAll(hosts, services, workloads, expiry, api);
            var history = await TryRead(() => History(db, job.Id, hosts.Result?.Counters ?? [], ct), ct);
            return new(DateTime.UtcNow, api.Result, hosts.Result,
                history, services.Result?.Etcd, services.Result?.Services, workloads.Result?.Pods, workloads.Result?.Events,
                workloads.Result?.Machines, expiry.Result?.Talos, expiry.Result?.Kubernetes);
        }
        finally { Directory.Delete(dir, true); }
    }

    private async Task<string> Output(string dir, string tool, string[] args, CancellationToken ct)
    {
        var result = await tools.Run(tool, args, ct, cwd: dir, seconds: 8);
        if (result.Code != 0) throw new SafeError("Monitoring request failed.");
        return result.Output;
    }
}
