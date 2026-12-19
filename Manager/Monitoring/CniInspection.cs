using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace Manager;

internal record CniInspection(DateTime Checked, string Observed, bool NodesReady, int Claims, int Policies, int BudgetsBlocking)
{
    internal static async Task<CniInspection> Read(Node[] expected, Func<string, Task<string>> get)
    {
        async Task<JsonElement[]> List(string path)
        {
            var data = await get(path + "?limit=500");
            if (data.Length > 8_000_000) throw new SafeError("Network review response too large. Inspect the inventory with kubectl.");
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            if (root.GetProperty("metadata").TryGetProperty("continue", out var next) && !string.IsNullOrEmpty(next.GetString()))
                throw new SafeError("Network review exceeds 500 objects per resource type. Inspect the complete inventory with kubectl.");
            return root.GetProperty("items").EnumerateArray().Select(item => item.Clone()).ToArray();
        }
        var nodes = await get("/api/v1/nodes?limit=26");
        var ready = TalosEngine.AllReady(nodes, expected);
        var agents = await List("/apis/apps/v1/daemonsets");
        var names = agents.Select(item => item.GetProperty("metadata").GetProperty("name").GetString()).ToHashSet();
        var observed = (names.Contains("cilium"), names.Overlaps(["kube-flannel", "kube-flannel-ds", "flannel"])) switch
        {
            (true, false) => "Cilium",
            (false, true) => "Flannel",
            (true, true) => "Both Cilium and Flannel. Check for a migration in progress.",
            _ => "Unknown. Inspect DaemonSets and CNI configuration."
        };
        var claims = await List("/api/v1/persistentvolumeclaims");
        var policies = await List("/apis/networking.k8s.io/v1/networkpolicies");
        var budgets = await List("/apis/policy/v1/poddisruptionbudgets");
        var blocked = budgets.Count(item => !item.TryGetProperty("status", out var status) ||
            !status.TryGetProperty("disruptionsAllowed", out var allowed) || allowed.GetInt32() <= 0);
        return new(DateTime.UtcNow, observed, ready, claims.Length, policies.Length, blocked);
    }
}

public partial class ConsoleService
{
    internal async Task<CniInspection> InspectNetwork(int id, CancellationToken ct)
    {
        await using var db = await Authorized();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == id && j.Status == "Complete", ct);
        if (job.Kubeconfig == null) throw new SafeError("Missing Kubernetes credentials.");
        var dir = Directory.CreateDirectory(Path.Combine(scratch.Root, $"talos-job-cni-{Guid.NewGuid():N}")).FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Combine(dir, "kubeconfig"), vault.Open("kubeconfig-" + id, job.Kubeconfig), ct);
            var result = await CniInspection.Read(job.Nodes.Where(n => !n.Removed).ToArray(), async path =>
            {
                var response = await machineTools.Run("kubectl", ["--kubeconfig", "kubeconfig", "--server", $"https://{job.Vip}:6443",
                    "--cache-dir", Path.Combine(dir, "cache"), "--request-timeout=5s", "get", "--raw=" + path],
                    limit.Token, cwd: dir, seconds: 8);
                if (response.Code != 0) throw new SafeError("Check API access and permission to read network and storage inventory.");
                return response.Output;
            });
            await using var check = await Authorized();
            if (!await check.Jobs.AnyAsync(j => j.Id == id && j.Status == "Complete" && j.Updated == job.Updated, ct))
                throw new SafeError("Deployment changed. Run the network check again.");
            return result;
        }
        finally { Directory.Delete(dir, true); }
    }
}
