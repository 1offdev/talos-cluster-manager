using Manager;
using System.Security.Cryptography;
using System.Text.Json;

internal static class SecurityAppChecks
{
    internal static async Task Run(string root)
    {
        var job = new Job { Name = "fixture", Plan = new("fixture", "192.0.2.19", new()), Vip = "192.0.2.19" };
        using var client = new HttpClient(new Release());
        foreach (var item in AddOn.Catalog.Where(a => SecurityApps.IsSecurity(a.Id) && a.Id != "falcon"))
        {
            var app = item with { Sha256 = Convert.ToHexStringLower(SHA256.HashData("fixture"u8)) };
            if (ReleaseSource.Integrations.Count(s => s.Id == app.Id) != 1 || !IntegrationProbe.Targets(app.Id, job.Name).Any())
                throw new Exception($"Missing health or update tracking for {app.Id}.");
            var tools = new Capture();
            Task Install() => new IntegrationInstaller(tools, root, app, default).Install(job, new(), client);
            await Install();
            var chart = SecurityApps.IsChart(app.Id);
            if (tools.Created != (app.Id == "kube-bench" ? 2 : 1) ||
                chart != (tools.Values != null) || tools.Privileged != SecurityApps.Privileged(app.Id) || !tools.Verified)
                throw new Exception($"Unexpected security installation for {app.Id}.");
            if (chart && (!SecurityApps.ChartSource(app.Id).Repo.StartsWith("https://", StringComparison.Ordinal) ||
                tools.Values != JsonSerializer.Serialize(SecurityApps.Values(app.Id, job.Name))))
                throw new Exception($"GitOps and installer defaults differ for {app.Id}.");
            if (app.Id == "spire")
            {
                foreach (var defaults in new[] { "", "true\ntrue" })
                {
                    tools = new Capture { Defaults = defaults };
                    try { await Install(); }
                    catch (SafeError e) when (tools.Created == 0 && tools.Values == null && e.Message.Contains("default storage class")) { continue; }
                    throw new Exception("SPIRE installed without an unambiguous default storage class.");
                }
            }
            tools = new Capture { Conflict = true };
            try { await Install(); }
            catch (SafeError e) when (tools.Created == 0 && tools.Values == null && !e.Message.Contains("sensitive-fixture")) { continue; }
            throw new Exception($"Conflict did not prevent mutation for {app.Id}.");
        }
        const string assessment = """
            {"kind":"Job","metadata":{"name":"kube-bench"},"status":{"conditions":[{"type":"Complete","status":"True","message":"sensitive-fixture"}]}}
            """;
        var result = IntegrationProbe.Parse("kube-bench", job.Plan, assessment);
        if (result.State != "Healthy" || result.Detail.Contains("sensitive-fixture") ||
            IntegrationProbe.Parse("kube-bench", job.Plan, assessment.Replace("Complete", "Failed")).State != "Degraded")
            throw new Exception("CIS assessment status is misleading or leaked job messages.");
        Console.WriteLine("PASS security installations, manifest conflicts, privileged namespaces, chart parity and CIS Job status");
    }

    private sealed class Release : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("fixture") });
    }

    private sealed class Capture : ITools
    {
        internal int Created;
        internal bool Privileged, Verified, Conflict;
        internal string Defaults = "true";
        internal string? Values;
        public Task<Result> Run(string tool, string[] args, CancellationToken ct, Dictionary<string, string>? env = null,
            string? cwd = null, int seconds = 120, string? input = null)
        {
            if (args[0] == "create")
            {
                Created++;
                if (input != null)
                {
                    using var document = JsonDocument.Parse(input);
                    if (document.RootElement.GetProperty("kind").GetString() != "Namespace")
                        throw new Exception("Unexpected resource created by security installer.");
                    Privileged = input.Contains("privileged");
                }
            }
            if (tool == "helm")
            {
                Values = input;
                Verified = args.Contains("--wait=watcher");
            }
            if (args[0] is "rollout" or "wait") Verified = true;
            var version = TalosEngine.Kubernetes.Split('.');
            var output = args[1] switch
            {
                "--raw=/version" => JsonSerializer.Serialize(new { major = version[0], minor = version[1] }),
                "can-i" => "yes",
                "storageclass" => Defaults,
                "crd" when Conflict => """
                    customresourcedefinition.apiextensions.k8s.io/vulnerabilityreports.aquasecurity.github.io
                    customresourcedefinition.apiextensions.k8s.io/externalsecrets.external-secrets.io
                    customresourcedefinition.apiextensions.k8s.io/kubearmorpolicies.security.kubearmor.com
                    customresourcedefinition.apiextensions.k8s.io/clusterspiffeids.spire.spiffe.io
                    customresourcedefinition.apiextensions.k8s.io/backups.velero.io
                    """,
                "-f" or "daemonsets" when Conflict => "sensitive-fixture",
                "namespace" when Conflict && (args.Contains("-l") || args.Contains("kube-bench")) => "sensitive-fixture",
                _ => ""
            };
            return Task.FromResult(new Result(0, output, ""));
        }
    }
}
