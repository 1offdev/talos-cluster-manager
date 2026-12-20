using Manager;
using System.Text.Json;

sealed class MonitorTools : ITools, IDashboardStream
{
    // Render the actual TUI against an unavailable loopback API. Never send a fixture to a real node.
    private readonly SemaphoreSlim config = new(1);
    public async Task Display(string dir, string address, DashboardControl control, Func<ReadOnlyMemory<byte>, Task> send, CancellationToken ct)
    {
        await config.WaitAsync(ct);
        try
        {
            var path = Path.Combine(dir, "talosconfig");
            if (File.ReadAllText(path).StartsWith("sensitive-value"))
            {
                var result = await new Tools().Run("talosctl",
                    ["gen", "config", "dashboard-check", "https://127.0.0.1:6443", "--output-types", "talosconfig", "--force"], ct, cwd: dir);
                if (result.Code != 0) throw new Exception("Could not create test credentials");
            }
        }
        finally { config.Release(); }
        await ((IDashboardStream)new Tools()).Display(dir, "127.0.0.1", control, send, ct);
    }

    public bool Unavailable;
    public int Requests;

    public Task<Result> Run(string tool, string[] args, CancellationToken ct, Dictionary<string, string>? env = null,
        string? cwd = null, int seconds = 120, string? input = null)
    {
        if (tool == "kubectl" && args is ["get", .., "--ignore-not-found", "--request-timeout=5s", "-o", "json"] &&
            args.Any(value => value is "flux-system" or "argocd"))
            return Task.FromResult(new Result(0, args[1] == "deployment/helm-controller"
                ? IntegrationHealthChecks.Workloads(IntegrationProbe.Targets("flux", "machine-test"), 1)
                : """{"items":[]}""", ""));
        if (tool == "kubectl" && args is [.., "get", var path] && path.StartsWith("--raw=/") &&
            path.Contains("limit=250") && File.ReadAllText(Path.Combine(cwd!, "kubeconfig")) == "test")
            return Task.FromResult(new Result(0, SecurityPostureChecks.Fixture(path[6..]), ""));
        if (tool == "kubectl" && args is ["get", .., "--request-timeout=6s", "-o", "json"] &&
            args[1].EndsWith("/machine-test-bootstrap") && File.ReadAllText(Path.Combine(cwd!, "kubeconfig")) == "test")
            return Task.FromResult(new Result(1, "", "synthetic-private-value"));
        if (tool == "kubectl" && args is [.., "get", "--raw=/apis/apps/v1/daemonsets?limit=500"
            or "--raw=/apis/policy/v1/poddisruptionbudgets?limit=500" or "--raw=/api/v1/persistentvolumeclaims?limit=500"
            or "--raw=/apis/networking.k8s.io/v1/networkpolicies?limit=500"])
            return Task.FromResult(new Result(0, """{"metadata":{},"items":[]}""", ""));
        if (tool != "kubectl" || args[^2] != "get" || !args.Contains("--server") ||
            args[^1] is not ("--raw=/readyz" or "--raw=/api/v1/nodes?limit=250" or "--raw=/api/v1/nodes?limit=26" or "--raw=/api/v1/nodes" or "--raw=/apis/metrics.k8s.io/v1beta1/nodes") ||
            File.ReadAllText(Path.Combine(cwd!, "kubeconfig")) != "sensitive-value")
            throw new Exception("Unexpected probe");
        Requests++;
        if (Unavailable) return Task.FromResult(new Result(1, "", "sensitive-value"));
        if (args[^1] == "--raw=/readyz") return Task.FromResult(new Result(0, "ok", ""));
        if (args[^1].StartsWith("--raw=/apis/metrics"))
            return Task.FromResult(new Result(0, JsonSerializer.Serialize(new
            {
                items = Enumerable.Range(1, 5).Select(i => new { metadata = new { name = "node" + i }, usage = new { cpu = "500m", memory = "1048576Ki" } })
            }), ""));
        var output = JsonSerializer.Serialize(new
        {
            metadata = new { },
            items = Enumerable.Range(1, 5).Select(i => new
            {
                metadata = new { name = "node" + i, labels = i <= 3 ? new Dictionary<string, string> { ["node-role.kubernetes.io/control-plane"] = "" } : new() },
                spec = new { unschedulable = i == 3 },
                status = new
                {
                    addresses = new[] { new { type = "InternalIP", address = $"192.0.2.{i}" } },
                    conditions = new[] { new { type = "Ready", status = i == 5 && Requests == 2 ? "False" : "True" } }
                }
            })
        });
        return Task.FromResult(new Result(0, output, ""));
    }
}
