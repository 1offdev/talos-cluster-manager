using Manager;
using System.Text.Json;

internal static class SecurityPostureChecks
{
    private const string Private = "sensitive-policy-value";

    internal static string Fixture(string path)
    {
        string Page(params object[] items) => JsonSerializer.Serialize(new { items, metadata = new { } });
        return path.Split('?')[0] switch
        {
            "/api/v1/namespaces/kube-system/pods" => Page(new
            {
                spec = new
                {
                    nodeName = "node-a",
                    containers = new[] { new { name = "kube-apiserver", command = new[]
                        { "kube-apiserver", "--audit-policy-file=" + Private, "--audit-log-path=-", "--encryption-provider-config=" + Private } } }
                }
            }),
            "/api/v1/namespaces" => Page(new { metadata = new { name = "default" } },
                new { metadata = new { name = "infra", labels = new Dictionary<string,string> { ["pod-security.kubernetes.io/enforce"] = "privileged" } } }),
            "/apis/networking.k8s.io/v1/networkpolicies" => Page(new { metadata = new { @namespace = "infra" } }),
            "/apis/rbac.authorization.k8s.io/v1/clusterrolebindings" => Page(
                new { roleRef = new { name = "system:discovery" } },
                new { roleRef = new { name = "cluster-admin" }, subjects = new[] { new { name = Private } } }),
            "/apis/aquasecurity.github.io/v1alpha1/clustercompliancereports" => Page(new
            {
                spec = new { compliance = new { platform = "k8s", type = "cis", description = Private } },
                status = new { updateTimestamp = DateTime.UtcNow.AddMinutes(-5), summary = new { passCount = 23 } }
            }),
            _ => throw new Exception("Unexpected security request.")
        };
    }

    internal static async Task Run()
    {
        var scan = new ObservationMonitor.SecurityScan();
        await scan.Query(path => Task.FromResult(Fixture(path)), default);
        var report = scan.Report(1, DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(10));
        SecurityFinding Finding(string title) => report.Findings.Single(f => f.Title == title);
        if (JsonSerializer.Serialize(report).Contains(Private) ||
            Finding("API audit logging").State != "Flags present" || Finding("Secrets at rest").State != "Flags present" ||
            !Finding("Network policies").Detail.Contains("1 of 2") || !Finding("Role bindings").Detail.Contains("1 of 2") ||
            !Finding("Pod Security Admission").Detail.Contains("1 privileged") ||
            !Finding("CIS benchmark").Detail.Contains("23 passed, 0 failed") ||
            Finding("Talos client").State != "Expired" || Finding("Kubernetes client").State != "Renew soon" ||
            scan.Report(2, null, null).Findings.First().State != "Unavailable")
            throw new Exception("Incorrect posture evidence or unsafe output.");

        int pages = 0;
        await scan.Query(path =>
        {
            if (path.Contains("networkpolicies"))
            {
                pages++;
                return Task.FromResult("""{"items":[],"metadata":{"continue":"opaque"}}""");
            }
            if (path.Contains("clusterrolebindings")) throw new ToolTimeout(Private);
            if (path.Contains("compliancereports")) return Task.FromResult("malformed");
            return Task.FromResult(Fixture(path).Replace("--audit-log-path", "--other").Replace("--encryption-provider-config=", "--encryption-provider-config-automatic-reload="));
        }, default);
        report = scan.Report(1, null, null);
        if (pages != 4 || Finding("Network policies").State != "Unavailable" || Finding("Role bindings").State != "Unavailable" ||
            Finding("CIS benchmark").State != "No result" || Finding("API audit logging").State != "Review" ||
            Finding("Secrets at rest").State != "Review" || JsonSerializer.Serialize(report).Contains(Private))
            throw new Exception("Incomplete or failed security reads were trusted.");
        try
        {
            await scan.Query(_ => throw new Exception("Should be cancelled"), new CancellationToken(true));
            throw new Exception("Security review ignored cancellation.");
        }
        catch (OperationCanceledException) { }
        Console.WriteLine("PASS security posture, partial pages, RBAC, CIS, expiry, failed reads, cancellation and redaction");
    }
}
