using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Manager;

public record Readiness(DateTime Checked, string Api, Dictionary<string, string> Nodes, int? Reported)
{
    public Usage? Usage { get; init; }
    public string[] Addresses { get; init; } = [];
    public bool Stale => DateTime.UtcNow - Checked > TimeSpan.FromSeconds(45);
    public string NodeStatus(Node node) =>
        Stale ? "Stale" : Nodes.GetValueOrDefault(node.Name, "Unknown");
    public int Ready => Nodes.Values.Count(s => s == "Ready");
}

// Share a short-lived read-only sample across dashboard tabs. No credentials in the cache.
public sealed class ClusterMonitor(IDbContextFactory<Store> dbFactory, Scratch scratch, ITools tools, Vault vault)
{
    private sealed class Sample
    {
        public readonly SemaphoreSlim Gate = new(1);
        public volatile Readiness? Value;
    }

    private readonly ConcurrentDictionary<int, Sample> samples = new();
    private readonly SemaphoreSlim probes = new(3);

    internal Dictionary<int, Readiness> Latest() => samples.Where(pair => pair.Value.Value != null)
        .ToDictionary(pair => pair.Key, pair => pair.Value.Value!);

    internal async Task<Readiness?> Read(int id, CancellationToken ct)
    {
        var sample = samples.GetOrAdd(id, _ => new());
        await sample.Gate.WaitAsync(ct);
        try
        {
            if (sample.Value is { } last && DateTime.UtcNow - last.Checked < TimeSpan.FromSeconds(15))
                return last;
            await probes.WaitAsync(ct);
            try
            {
                await using var db = await dbFactory.CreateDbContextAsync(ct);
                var job = await db.Jobs.AsNoTracking().Where(j => j.Id == id && j.Status == "Complete")
                    .Select(j => new { j.Vip, j.Resources, j.Kubeconfig }).SingleOrDefaultAsync(ct);
                if (job?.Kubeconfig == null) return null;
                var config = vault.Open("kubeconfig-" + id, job.Kubeconfig);
                var result = await Probe(job.Vip, config, JsonSerializer.Deserialize<Node[]>(job.Resources)!, ct);
                return sample.Value = result.Reported != null ? result :
                    result with { Addresses = sample.Value?.Addresses ?? [] };
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Tool output may contain credentials. A failed read cannot establish node health.
                return sample.Value = new(DateTime.UtcNow, "Unavailable", new(), null) { Addresses = sample.Value?.Addresses ?? [] };
            }
            finally { probes.Release(); }
        }
        finally { sample.Gate.Release(); }
    }

    internal async Task<Readiness> Probe(string vip, string config, Node[] nodes, CancellationToken ct)
    {
        var dir = Directory.CreateDirectory(Path.Combine(scratch.Root, "talos-job-monitor-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "kubeconfig"), config, ct);
            Task<Result> Get(string path) => tools.Run("kubectl",
                ["--kubeconfig", "kubeconfig", "--server", $"https://{vip}:6443", "--cache-dir", Path.Combine(dir, "cache"),
                 "--request-timeout=5s", "get", "--raw=" + path], ct, cwd: dir, seconds: 8);

            var api = await Get("/readyz");
            if (api.Code != 0) return new(DateTime.UtcNow, "Unavailable", new(), null);
            if (api.Output.Trim() != "ok") return new(DateTime.UtcNow, "Not ready", new(), null);
            var response = await Get("/api/v1/nodes");
            if (response.Code != 0) return new(DateTime.UtcNow, "Ready", new(), null);
            var sample = Parse(response.Output, nodes);
            if (sample.Reported != nodes.Length || sample.Nodes.Values.Any(s => s is "Not found" or "Ambiguous")) return sample;
            try
            {
                var metrics = await Get("/apis/metrics.k8s.io/v1beta1/nodes");
                if (metrics.Code == 0) return sample with { Usage = Usage.Parse(response.Output, metrics.Output) };
            }
            catch (Exception) when (!ct.IsCancellationRequested) { /* Optional API. Preserve readiness. */ }
            return sample;
        }
        finally { Directory.Delete(dir, true); }
    }

    internal static Readiness Parse(string json, Node[] expected)
    {
        using var doc = JsonDocument.Parse(json);
        var items = doc.RootElement.GetProperty("items");
        HashSet<string> addresses = [];
        var statuses = expected.ToDictionary(n => n.Name, _ => "Not found");
        foreach (var item in items.EnumerateArray())
        {
            var status = item.GetProperty("status");
            var control = item.GetProperty("metadata").GetProperty("labels").TryGetProperty("node-role.kubernetes.io/control-plane", out _);
            var ips = status.GetProperty("addresses").EnumerateArray()
                .Where(a => a.GetProperty("type").GetString() is "InternalIP" or "ExternalIP")
                .Select(a => a.GetProperty("address").GetString()!).ToArray();
            addresses.UnionWith(ips);
            var matches = expected.Where(n => n.Ip != null && status.GetProperty("addresses").EnumerateArray()
                .Any(a => a.GetProperty("type").GetString() == "InternalIP" && a.GetProperty("address").GetString() == n.Ip)).ToArray();
            foreach (var node in matches)
            {
                var state = matches.Length > 1 || statuses[node.Name] != "Not found" ? "Ambiguous" :
                    node.Control != control ? "Role changed" : "Unknown";
                if (state == "Unknown" && status.TryGetProperty("conditions", out var conditions))
                    foreach (var condition in conditions.EnumerateArray())
                        if (condition.GetProperty("type").GetString() == "Ready")
                            state = condition.GetProperty("status").GetString() switch
                            {
                                "True" => "Ready",
                                "False" => "Not ready",
                                _ => "Unknown"
                            };
                statuses[node.Name] = state;
            }
        }
        return new(DateTime.UtcNow, "Ready", statuses, items.GetArrayLength()) { Addresses = addresses.ToArray() };
    }
}
