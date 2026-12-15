using System.Globalization;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Manager;

public record TalosService(string Machine, string Name, string State, string Health);
public record EtcdMember(string Machine, string Id, string LeaderId, long Index, long Term, long Applied, bool Learner, bool Error);
public record EtcdReport(EtcdMember[] Members, int Expected)
{
    public string? Leader => Members.Length > 0 && Members.All(m => m.LeaderId == Members[0].LeaderId)
        ? Members.FirstOrDefault(m => m.Id == Members[0].LeaderId)?.Machine : null;
    public bool Converged => Leader != null && Members.Length == Expected &&
        Members.All(m => !m.Error && !m.Learner && m.Term == Members[0].Term && m.Applied <= m.Index);
}
public record ServiceLine(DateTime? At, string Level, string Category);

public sealed partial class ObservationMonitor
{
    private record Expirations(DateTime? Talos, DateTime? Kubernetes);
    private record TalosState(EtcdReport? Etcd, TalosService[]? Services);
    private static readonly string[] LogServices = ["kubelet", "containerd", "etcd", "apid", "machined", "trustd", "cri"];
    public static IEnumerable<string> SupportedLogs(Node machine) => LogServices.Where(s => machine.Control || s is not ("etcd" or "trustd"));

    private async Task<Expirations> Certificates(string dir, bool talos, bool kube, CancellationToken ct)
    {
        DateTime? talosExpiry = null, kubeExpiry = null;
        if (talos)
        {
            try
            {
                var info = await Output(dir, "talosctl", ["--talosconfig", "talosconfig", "config", "info", "-o", "json"], ct);
                using var doc = JsonDocument.Parse(info);
                if (DateTime.TryParseExact(doc.RootElement.GetProperty("certNotAfter").GetString(), "yyyy-MM-dd",
                    CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var date))
                    talosExpiry = date;
            }
            catch (Exception) when (!ct.IsCancellationRequested) { }
        }
        if (kube)
        {
            try
            {
                var cert = await Output(dir, "kubectl", ["--kubeconfig", "kubeconfig", "config", "view",
                    "--raw", "--minify", "-o", "jsonpath={.users[0].user.client-certificate-data}"], ct);
                using var parsed = X509Certificate2.CreateFromPem(Encoding.ASCII.GetString(Convert.FromBase64String(cert)));
                kubeExpiry = parsed.NotAfter.ToUniversalTime();
            }
            catch (Exception) when (!ct.IsCancellationRequested) { }
        }
        return new(talosExpiry, kubeExpiry);
    }

    private static bool HasAddress(Node node) => IPAddress.TryParse(node.Ip, out var address) &&
        address.ToString() == node.Ip && address.GetAddressBytes().Length == 4;

    internal static string[] Targets(Node[] nodes, IEnumerable<Node> requested)
    {
        var controls = nodes.Where(n => n.Control && HasAddress(n)).Select(n => n.Ip).ToArray();
        var addresses = requested.Where(HasAddress).Select(n => n.Ip).ToArray();
        if (controls.Length == 0 || addresses.Length == 0) throw new SafeError("Missing control-plane or machine addresses.");
        return ["--talosconfig", "talosconfig", "-e", string.Join(',', controls), "-n", string.Join(',', addresses)];
    }

    private async Task<TalosState> LoadTalos(string dir, Node[] nodes, bool available, CancellationToken ct)
    {
        if (!available) return new(null, null);
        var controls = nodes.Where(n => n.Control).ToArray();
        var etcd = TryRead(async () => ParseEtcd(await Output(dir, "talosctl",
            ["etcd", "status", .. Targets(nodes, controls)], ct), controls), ct);
        var services = TryRead(async () => ParseServices(await Output(dir, "talosctl",
            ["services", .. Targets(nodes, nodes)], ct), nodes), ct);
        await Task.WhenAll(etcd, services);
        return new(etcd.Result, services.Result);
    }

    // The pinned talosctl has no JSON option for these two commands.
    // Its Go tabwriter uses at least three spaces of padding between fields.
    internal static EtcdReport ParseEtcd(string output, Node[] controls)
    {
        var members = new List<EtcdMember>();
        foreach (var line in output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("NODE ") || line.StartsWith("NODE\t")) continue;
            var column = Regex.Split(line, @"\t+| {2,}");
            var node = controls.SingleOrDefault(n => n.Ip == column[0]);
            if (node == null || column.Length < 11 || !Regex.IsMatch(column[1], @"\A[0-9a-fA-F]{1,16}\z") ||
                !Regex.IsMatch(column[4], @"\A[0-9a-fA-F]{1,16}\z") || !long.TryParse(column[5], out var index) ||
                !long.TryParse(column[6], out var term) || !long.TryParse(column[7], out var applied) ||
                !bool.TryParse(column[8], out var learner) || members.Any(m => m.Machine == node.Name || m.Id == column[1]))
                throw new SafeError("Unrecognized etcd status.");
            members.Add(new(node.Name, column[1], column[4], index, term, applied, learner, column.Length > 11));
        }
        if (members.Count == 0) throw new SafeError("No etcd members reported.");
        return new(members.ToArray(), controls.Length);
    }

    internal static TalosService[] ParseServices(string output, Node[] nodes)
    {
        var services = new List<TalosService>();
        foreach (var line in output.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split((char[]?)null, 5, StringSplitOptions.RemoveEmptyEntries);
            var node = nodes.SingleOrDefault(n => n.Ip == fields[0]);
            if (node == null || fields.Length < 4 || !Regex.IsMatch(fields[1], @"\A[a-zA-Z0-9._-]{1,80}\z")) continue;
            var state = fields[2] is "Running" or "Finished" or "Waiting" or "Failed" or "Starting" or "Stopped"
                or "Stopping" or "Preparing" or "Pre" or "Skipped" ? fields[2] : "Unknown";
            services.Add(new(node.Name, fields[1], state, fields[3] is "OK" or "Fail" ? fields[3] : "Unknown"));
        }
        if (services.Count == 0) throw new SafeError("No Talos services reported.");
        return services.ToArray();
    }

    internal async Task<ServiceLine[]> Log(int id, string machine, string service, CancellationToken ct)
    {
        if (!LogServices.Contains(service)) throw new SafeError("Select a supported Talos service.");
        await using var db = await factory.CreateDbContextAsync(ct);
        var job = await Load(db, id, ct);
        var node = job.Nodes.SingleOrDefault(n => n.Name == machine && !n.Removed && !n.Removing);
        if (node == null || (!node.Control && service is "etcd" or "trustd"))
            throw new SafeError("Choose a current machine running this service.");
        await concurrency.WaitAsync(ct);
        try
        {
            var dir = DirectoryForProbe();
            try
            {
                if (!await WriteConfig(job, dir, "talosconfig", job.Talosconfig, ct)) throw new SafeError("Talos credentials unavailable.");
                var raw = await Output(dir, "talosctl", ["logs", service, "--tail", "80", .. Targets(job.Nodes, [node])], ct);
                return ParseLog(raw);
            }
            finally { Directory.Delete(dir, true); }
        }
        finally { concurrency.Release(); }
    }

    // Logs can contain multiline credentials and machine configs. Build a new
    // projection from known error signatures, never echo a substring of a message.
    internal static ServiceLine[] ParseLog(string output)
    {
        var lines = new List<ServiceLine>();
        foreach (var line in output.Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(80))
        {
            var stamp = Regex.Match(line, @"\b\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})");
            DateTime? at = DateTimeOffset.TryParse(stamp.Value, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal, out var parsed) ? parsed.UtcDateTime : null;
            bool Has(string part) => line.Contains(part, StringComparison.OrdinalIgnoreCase);
            string level = Has("error") || Has("failed") || Has("fatal") ? "Error" :
                Has("warn") ? "Warning" : Has("info") ? "Info" : "Other";
            string category = Has("certificate") || Has("x509") ? "Certificate validation" :
                Has("denied") || Has("unauthorized") ? "Access denied" :
                Has("timeout") || Has("timed out") || Has("deadline exceeded") ? "Timeout" :
                Has("connection refused") ? "Connection refused" : Has("no space left") ? "Disk full" :
                Has("out of memory") || Has("oomkill") ? "Memory pressure" :
                Has("no such host") ? "DNS lookup" : Has("pull image") || Has("pulling image") ? "Image pull" :
                Has("leader") ? "Leadership" : Has("restarted") ? "Restart" :
                Has("started") ? "Started" : Has("shutdown") ? "Shutdown" : "Message withheld";
            lines.Add(new(at, level, category));
        }
        return lines.AsEnumerable().Reverse().ToArray();
    }
}
