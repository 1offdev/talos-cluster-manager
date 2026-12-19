using Manager;
using System.Text.Json;

internal static class CiliumChecks
{
    private sealed class Fixture(string scenario) : ITools
    {
        internal Guid? Intent;
        internal int Installs;
        internal bool Ready;
        internal bool Observed;
        public Task<Result> Run(string tool, string[] args, CancellationToken ct, Dictionary<string, string>? env = null,
            string? cwd = null, int seconds = 120, string? input = null)
        {
            ct.ThrowIfCancellationRequested();
            Result Ok(string body = "") => new(0, body, "");
            var result = (tool, args[0]) switch
            {
                ("talosctl", "kubeconfig") => Ok(),
                ("kubectl", "get") when args.Contains("--raw=/readyz") => Api(),
                ("kubectl", "get") when Ready => Ok(scenario == "conflict" ? "daemonset/kube-flannel" : ""),
                ("helm", "list") => Ok(scenario == "release" ? "cilium" : ""),
                ("helm", "install") when Ready && Intent != null && args.Contains($"tcm-cilium-{Intent:N}") &&
                    input!.Contains("mtls: true") && input.Contains("kubeProxyReplacement: false") && !input.Contains("SYS_MODULE")
                    => Install(),
                ("helm", "history") => Ok(JsonSerializer.Serialize(new[] { new
                {
                    chart = "cilium-" + CiliumBootstrap.Version,
                    description = scenario == "foreign" ? "unknown" : $"tcm-cilium-{Intent:N}",
                    status = scenario == "pending" ? "pending-install" : "deployed"
                } })),
                ("kubectl", "rollout") when args.Contains("deployment/hubble-relay") => Rollout(),
                _ => throw new Exception("Unexpected Cilium sequence.")
            };
            return Task.FromResult(result);
            Result Api() { Ready = true; return Ok("ok"); }
            Result Install() { Installs++; return scenario == "ambiguous" ? new Result(1, "", "sensitive") : Ok(); }
            Result Rollout() { Observed = true; return scenario == "unready" ? new Result(1, "", "sensitive") : Ok(); }
        }
    }

    internal static async Task Run(TalosEngine engine, Plan plan, string dir, string secrets, CancellationToken ct)
    {
        var selected = plan with { CiliumVersion = CiliumBootstrap.Version };
        await engine.Generate(dir, selected, secrets, ct);
        var control = await File.ReadAllTextAsync(Path.Combine(dir, "controlplane.yaml"), ct);
        var worker = await File.ReadAllTextAsync(Path.Combine(dir, "worker.yaml"), ct);
        if (control.Contains("Flannel") || control.Contains("flannel.1") || worker.Contains("flannel.1") ||
            !control.Contains("kind: KubeProxyConfig") || !control.Contains("kind: Layer2VIPConfig"))
            throw new Exception("Cilium configuration retained Flannel or dropped kube-proxy or the VIP.");
        var template = ClusterTemplate.From(selected with { CiliumInstall = Guid.NewGuid() }).Export();
        if (ClusterTemplate.Parse(template).CiliumVersion != CiliumBootstrap.Version || template.Contains("ciliumInstall"))
            throw new Exception("Templates must retain the CNI version without carrying the previous intent.");
        foreach (var scenario in new[] { "ok", "conflict", "release", "ambiguous", "foreign", "pending", "unready" })
        {
            var tools = new Fixture(scenario);
            var bootstrap = new CiliumBootstrap(tools, dir, null);
            await bootstrap.WaitForApi("192.0.2.10", ct);
            async Task Attempt(bool success)
            {
                try
                {
                    await bootstrap.Install(selected with { CiliumInstall = tools.Intent }, intent =>
                    {
                        if (tools.Intent != null) throw new Exception("Repeated CNI install intent.");
                        tools.Intent = intent;
                        return Task.CompletedTask;
                    }, ct);
                    if (!success) throw new Exception("Unsafe CNI adoption or readiness.");
                }
                catch (SafeError ex) when (!success && !ex.Message.Contains("sensitive")) { }
            }
            await Attempt(scenario == "ok");
            if (scenario is "release" or "conflict")
            {
                if (tools.Installs != 0 || tools.Intent != null) throw new Exception("Conflicting CNI installation.");
                continue;
            }
            await Attempt(scenario is "ok" or "ambiguous");
            if (tools.Installs != 1 || tools.Observed != (scenario is "ok" or "ambiguous" or "unready"))
                throw new Exception("Blind Cilium retry or missed rollout.");
        }
        var scan = await CniInspection.Read([new Node("worker", false, Ip: "192.0.2.7")], path => Task.FromResult(
            path.Split('?')[0] switch
            {
                "/api/v1/nodes" => """{"items":[{"metadata":{"labels":{}},"status":{"conditions":[{"type":"Ready","status":"True"}],"addresses":[{"type":"InternalIP","address":"192.0.2.7"}]}}]}""",
                "/apis/apps/v1/daemonsets" => """{"metadata":{},"items":[{"metadata":{"name":"kube-flannel"}}]}""",
                "/apis/policy/v1/poddisruptionbudgets" => """{"metadata":{},"items":[{"status":{"disruptionsAllowed":0}}]}""",
                _ => """{"metadata":{},"items":[]}"""
            }));
        if (!scan.NodesReady || scan.Observed != "Flannel" || scan.BudgetsBlocking != 1)
            throw new Exception("Incorrect network migration risk report.");
        Console.WriteLine("PASS Cilium generation, ownership, ambiguous retry, rollout and network migration checks");
    }
}
