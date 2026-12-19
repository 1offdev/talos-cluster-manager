using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace Manager;

internal record SecurityPosture(DateTime Checked, SecurityFinding[] Findings);
internal record SecurityFinding(string Title, string State, string Detail, string Advice)
{
    internal bool Attention => State is "Review" or "Unavailable" or "Expired" or "Renew soon" or "Stale";
}

public partial class ConsoleService
{
    internal async Task<SecurityPosture> SecurityReview(int id, CancellationToken ct)
    {
        await using var db = await Authorized();
        var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == id && j.Status == "Complete", ct);
        if (job.Plan.Imported) throw new SafeError("Select a completed managed cluster.");
        var result = await observations.ReadSecurity(job, ct);
        await using var check = await Authorized();
        if (!await check.Jobs.AnyAsync(j => j.Id == id && j.Status == "Complete" && j.Updated == job.Updated, ct))
            throw new SafeError("Cluster changed. Refresh the review.");
        return result;
    }
}

public sealed partial class ObservationMonitor
{
    private readonly SemaphoreSlim securityConcurrency = new(2);

    internal async Task<SecurityPosture> ReadSecurity(Job job, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(28));
        var token = limit.Token;
        await securityConcurrency.WaitAsync(token);
        try
        {
            var dir = DirectoryForProbe();
            try
            {
                var kube = await WriteConfig(job, dir, "kubeconfig", job.Kubeconfig, token);
                var talos = await WriteConfig(job, dir, "talosconfig", job.Talosconfig, token);
                var expiry = await Certificates(dir, talos, kube, token);
                var scan = new SecurityScan();
                if (kube)
                    await scan.Query(path => Output(dir, "kubectl", ["--kubeconfig", "kubeconfig",
                        "--server", $"https://{job.Vip}:6443", "--cache-dir", Path.Combine(dir, "cache"),
                        "--request-timeout=5s", "get", "--raw=" + path], token), ct);
                return scan.Report(job.Plan.ControlCount, expiry.Talos, expiry.Kubernetes);
            }
            finally { Directory.Delete(dir, true); }
        }
        finally { securityConcurrency.Release(); }
    }

    // Project each page before disposal. Never retain pod specs, role subjects, tool output or report descriptions.
    internal sealed class SecurityScan
    {
        private record ApiServer(string Node, bool Audit, bool Encryption);
        private record Space(string Name, string Enforce);
        private record Compliance(DateTime Updated, int Failed, int Passed);
        private List<ApiServer>? servers;
        private List<Space>? spaces;
        private List<string>? policies;
        private List<bool>? grants;
        private List<Compliance?>? reports;

        internal async Task Query(Func<string, Task<string>> read, CancellationToken ct)
        {
            async Task<List<T>?> List<T>(string path, Func<JsonElement, T> project)
            {
                return await TryRead(async () =>
                {
                    List<T> items = [];
                    var query = path + (path.Contains('?') ? "&" : "?") + "limit=250";
                    var next = "";
                    for (var page = 0; page < 4; page++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var body = await read(query + next);
                        if (body.Length > 8_000_000) throw new SafeError("Response too large.");
                        using var document = JsonDocument.Parse(body);
                        var root = document.RootElement;
                        var rows = root.GetProperty("items");
                        if (rows.GetArrayLength() > 250) throw new SafeError("Unexpected page size.");
                        foreach (var item in rows.EnumerateArray()) items.Add(project(item));
                        var cursor = Field(root.GetProperty("metadata"), "continue");
                        if (cursor.ValueKind == JsonValueKind.Undefined || cursor.GetString() == "") return items;
                        if (cursor.GetString() is not { Length: > 0 and <= 4096 } value) break;
                        next = "&continue=" + Uri.EscapeDataString(value);
                    }
                    throw new SafeError("Incomplete collection.");
                }, ct);
            }

            var pods = List("/api/v1/namespaces/kube-system/pods?labelSelector=component%3Dkube-apiserver", Server);
            var namespaces = List("/api/v1/namespaces", item =>
            {
                var meta = item.GetProperty("metadata");
                return new Space(Name(meta, "name"), Identifier(Field(meta, "labels"), "pod-security.kubernetes.io/enforce"));
            });
            await Task.WhenAll(pods, namespaces);
            servers = await pods;
            spaces = await namespaces;
            var network = List("/apis/networking.k8s.io/v1/networkpolicies", item => Name(item.GetProperty("metadata"), "namespace"));
            var bindings = List("/apis/rbac.authorization.k8s.io/v1/clusterrolebindings", item =>
                item.GetProperty("roleRef").GetProperty("name").GetString() == "cluster-admin");
            await Task.WhenAll(network, bindings);
            policies = await network;
            grants = await bindings;
            reports = await List("/apis/aquasecurity.github.io/v1alpha1/clustercompliancereports", CisReport);
        }

        private static string Name(JsonElement item, string field)
        {
            var value = Identifier(item, field);
            return value == "—" ? throw new SafeError("Missing resource identity.") : value;
        }

        private static ApiServer Server(JsonElement pod)
        {
            var spec = pod.GetProperty("spec");
            var container = Elements(spec, "containers").Single(c => Identifier(c, "name") == "kube-apiserver");
            var args = Elements(container, "command").Concat(Elements(container, "args")).Select(e => e.GetString()).ToArray();
            bool Flag(string name) => args.Any(arg => arg != null && arg.StartsWith(name + "=", StringComparison.Ordinal)
                && arg.Length > name.Length + 1);
            return new(Name(spec, "nodeName"), Flag("--audit-policy-file") &&
                (Flag("--audit-log-path") || Flag("--audit-webhook-config-file")), Flag("--encryption-provider-config"));
        }

        private static Compliance? CisReport(JsonElement report)
        {
            var spec = Field(Field(report, "spec"), "compliance");
            if (Identifier(spec, "platform") != "k8s" || Identifier(spec, "type") != "cis") return null;
            var status = Field(report, "status");
            var summary = Field(status, "summary");
            // Trivy omits zero counters, including failCount on a clean report.
            int Count(string key)
            {
                var value = Field(summary, key);
                if (value.ValueKind == JsonValueKind.Undefined) return 0;
                return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number) ? number : -1;
            }
            var failed = Count("failCount");
            var passed = Count("passCount");
            if (Field(status, "updateTimestamp") is not { ValueKind: JsonValueKind.String } time ||
                !time.TryGetDateTimeOffset(out var updated) || updated.UtcDateTime > DateTime.UtcNow ||
                failed < 0 || passed < 0 || (failed == 0 && passed == 0)) return null;
            return new(updated.UtcDateTime, failed, passed);
        }

        internal SecurityPosture Report(int controls, DateTime? talosExpiry, DateTime? kubeExpiry)
        {
            var now = DateTime.UtcNow;
            SecurityFinding Provider(string title, Func<ApiServer, bool> check, string evidence, string advice)
            {
                if (controls < 1 || servers?.Count != controls || servers.Select(s => s.Node).Distinct().Count() != controls)
                    return new(title, "Unavailable", "Could not identify one API server pod per control plane.", advice);
                var found = servers.Count(check);
                return new(title, found == controls ? "Flags present" : "Review",
                    $"API servers with {evidence} · {found} of {controls}.", advice);
            }
            SecurityFinding Certificate(string title, DateTime? expiry) => expiry == null
                ? new(title, "Unavailable", "Client certificate date unknown.", "Check the stored configuration and local tools.")
                : new(title, expiry.Value.Date < now.Date ? "Expired" : expiry <= now.AddDays(30) ? "Renew soon" : "Current",
                    $"Client certificate expires {expiry:yyyy-MM-dd} UTC.", "Plan credential rotation under Maintenance before expiry.");

            return new(now, [
                Provider("API audit logging", server => server.Audit, "an audit policy and output",
                    "Confirm events reach your log destination and check retention."),
                Provider("Secrets at rest", server => server.Encryption, "an encryption configuration",
                    "Check the active provider and Secret migration. Flags alone cannot prove stored data is encrypted."),
                PodSecurity(), Network(), Access(), Certificate("Talos client", talosExpiry),
                Certificate("Kubernetes client", kubeExpiry), Benchmark(now)
            ]);
        }

        private SecurityFinding PodSecurity()
        {
            const string title = "Pod Security Admission";
            if (spaces is not { Count: > 0 }) return Missing(title);
            var restricted = spaces.Count(s => s.Enforce == "restricted");
            var baseline = spaces.Count(s => s.Enforce == "baseline");
            var privileged = spaces.Where(s => s.Enforce == "privileged").ToArray();
            return new(title, restricted == spaces.Count ? "Labeled" : "Review",
                $"{restricted} restricted, {baseline} baseline, {privileged.Length} privileged, " +
                $"{spaces.Count - restricted - baseline - privileged.Length} without a recognized enforcement label." + Examples("Privileged namespaces", privileged),
                "Check cluster defaults and exemptions. Test stricter rules in warn mode first.");
        }

        private SecurityFinding Network()
        {
            const string title = "Network policies";
            if (spaces is not { Count: > 0 } || policies == null) return Missing(title);
            var covered = policies.ToHashSet();
            var missing = spaces.Where(s => !covered.Contains(s.Name)).ToArray();
            return new(title, missing.Length == 0 ? "Present" : "Review",
                $"{missing.Length} of {spaces.Count} namespaces lack a Kubernetes NetworkPolicy." + Examples("Examples", missing),
                "Verify pod selectors and traffic. Flannel alone cannot enforce policy. Cilium can also use its own rules.");
        }

        private static string Examples(string label, Space[] items) => items.Length == 0 ? "" :
            " " + label + " include " + string.Join(", ", items.Take(4).Select(s => s.Name)) + (items.Length > 4 ? " and others." : ".");

        private SecurityFinding Access() => grants == null ? Missing("Role bindings") :
            new("Role bindings", grants.Any(v => v) ? "Review" : "None found", $"{grants.Count(v => v)} of {grants.Count} ClusterRoleBindings grant cluster-admin.",
                "Confirm every subject needs full access. Include built-in bindings and review custom roles separately.");

        private static SecurityFinding Missing(string title) => new(title, "Unavailable", "No complete inventory.",
            "Check API access and list permissions. Collections over 1,000 items need manual review.");

        private SecurityFinding Benchmark(DateTime now)
        {
            const string title = "CIS benchmark";
            var report = reports?.OfType<Compliance>().MaxBy(r => r.Updated);
            if (report == null)
                return new(title, "No result", "No readable Trivy Kubernetes CIS summary.",
                    "TCM leaves Trivy compliance scans off by default. Check scan settings and permissions, or review a Talos-compatible kube-bench report.");
            return new(title, report.Updated < now.AddDays(-1) ? "Stale" : report.Failed > 0 ? "Review" : "Reported",
                $"Latest Trivy summary · {report.Passed} passed, {report.Failed} failed on {report.Updated:yyyy-MM-dd HH:mm} UTC.",
                "Check benchmark applicability and manual controls. Reports older than 24 hours are stale.");
        }
    }
}
