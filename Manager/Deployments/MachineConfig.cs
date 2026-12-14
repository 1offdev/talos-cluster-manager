using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using YamlDotNet.RepresentationModel;

namespace Manager;

// Never send the raw Talos resource, tool output or a generic YAML tree to a circuit.
internal record MachineSnapshot(string Digest, string Role, string[] Documents, Dictionary<string, string> Labels)
{
    internal static readonly string[] Editable = ["workload", "environment", "tier", "zone", "region"];

    [System.Text.Json.Serialization.JsonIgnore]
    internal string? ProtectedDigest { get; init; }

    internal static void ValidateLabel(string key, string value)
    {
        if (!Editable.Contains(key) || value.Length is 0 or > 63 ||
            Topology.Pairs(key + "=" + value).GetValueOrDefault(key) != value)
            throw new SafeError("Enter a single Kubernetes label value, up to 63 characters.");
    }

    internal static MachineSnapshot Read(string yaml, Plan plan, Node node)
    {
        var docs = LimitedYaml.Load(yaml).Documents.Select(d => (YamlMappingNode)d.RootNode).ToArray();
        static string? Text(YamlNode? doc, string key) =>
            doc is YamlMappingNode map && map.Children.TryGetValue(key, out var value) ? (value as YamlScalarNode)?.Value : null;
        var role = Text(docs.Single(d => d.Children.ContainsKey("machine"))["machine"], "type");
        var cluster = docs.Single(d => Text(d, "kind") == "KubeClusterConfig");
        if (role != (node.Control ? "controlplane" : "worker") || Text(cluster, "clusterName") != plan.Name ||
            Text(cluster, "endpoint") != $"https://{plan.Vip}:6443")
            throw new SafeError("Machine role or cluster identity differs from the deployment. Verify the VM and Talos endpoint.");
        var labels = new Dictionary<string, string>();
        var kubeNode = docs.Single(d => Text(d, "kind") == "KubeNodeConfig");
        var digest = Fingerprint(docs);
        // Hash every other setting separately to detect changes outside the
        // reviewed labels, including the role labels and control-plane taints.
        if (kubeNode.Children.TryGetValue("labels", out var map))
        {
            var labelMap = (YamlMappingNode)map;
            foreach (var key in Editable)
            {
                if (!labelMap.Children.ContainsKey(key)) continue;
                if (Text(labelMap, key) is not { Length: <= 63 } value)
                    throw new SafeError("Cannot verify the scheduling labels on this VM.");
                labels[key] = value;
                labelMap.Children.Remove(key);
            }
            if (labelMap.Children.Count == 0) kubeNode.Children.Remove("labels");
        }
        string[] visible = ["KubeNodeConfig", "KubeClusterConfig", "KubeletConfig", "EthernetConfig", "Layer2VIPConfig",
            "UnattendedInstallConfig", "KubeNetworkConfig", "KubeAPIServerConfig", "KubeEtcdConfig", "HostnameConfig"];
        var kinds = docs.Select(d => Text(d, "kind")).OfType<string>().Where(visible.Contains).ToArray();
        return new(digest, role, kinds, labels) { ProtectedDigest = Fingerprint(docs) };
    }

    private static string Fingerprint(YamlMappingNode[] docs)
    {
        var normalized = JsonSerializer.Serialize(docs.Select(Canonical));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
    }

    // Compare the complete document stream, ignoring comments and mapping order.
    static object Canonical(YamlNode node) => node switch
    {
        YamlMappingNode map => map.Children.OrderBy(pair => ((YamlScalarNode)pair.Key).Value, StringComparer.Ordinal)
            .ToDictionary(p => ((YamlScalarNode)p.Key).Value!, p => Canonical(p.Value)),
        YamlSequenceNode seq => seq.Children.Select(Canonical).ToArray(),
        YamlScalarNode scalar => new { scalar.Value, scalar.Style },
        _ => throw new InvalidDataException()
    };
}

internal record MachineRevision(DateTime Time, string Source, MachineSnapshot Snapshot);
internal record MachineView(string VmId, string Name, MachineSnapshot Current, MachineRevision[] History, MachineEdit? Pending)
{
    public bool Drift => History.Last().Snapshot.Digest != Current.Digest;
}


internal static class MachineLedger
{
    public static Task Initialize(Store db) => db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS MachineEdits (JobId INTEGER PRIMARY KEY, Payload TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS MachineHistory (
          JobId INTEGER NOT NULL, VmId TEXT NOT NULL, Payload TEXT NOT NULL, PRIMARY KEY(JobId, VmId));
        """);

    internal static async Task<MachineEdit?> Pending(Store db, Vault vault, int job)
    {
        var row = await db.Database.SqlQuery<string>($"SELECT Payload AS Value FROM MachineEdits WHERE JobId = {job}").SingleOrDefaultAsync();
        return row == null ? null : JsonSerializer.Deserialize<MachineEdit>(vault.Open("edit-" + job, row));
    }

    internal static async Task<MachineRevision[]> Read(Store db, Vault vault, Job job, Node node)
    {
        var row = await db.Database.SqlQuery<string>(
            $"SELECT Payload AS Value FROM MachineHistory WHERE JobId = {job.Id} AND VmId = {node.Id}").SingleOrDefaultAsync();
        if (row != null)
            return JsonSerializer.Deserialize<MachineRevision[]>(vault.Open($"history-{job.Id}-{node.Id}", row))!;
        if (job.Generated == null) throw new SafeError("Original machine configuration is unavailable.");
        var files = JsonSerializer.Deserialize<Dictionary<string, string>>(vault.Open($"job-{job.Id}", job.Generated))!;
        var yaml = files.GetValueOrDefault($"{node.Name}.yaml") ??
            files[node.Control ? "controlplane.yaml" : node.Group == null ? "worker.yaml" : $"group-{node.Group}.yaml"];
        return [new(default, "Generated role configuration", MachineSnapshot.Read(yaml, job.Plan, node))];
    }

    internal static async Task Finish(Store db, Vault vault, Job job, MachineView view, string outcome, bool record)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        if (view.Pending == null || await Pending(db, vault, job.Id) != view.Pending)
            throw new SafeError("The pending machine operation changed. Inspect the VM again.");
        if (record)
        {
            var history = view.History.Append(new(DateTime.UtcNow, outcome, view.Current)).TakeLast(40).ToArray();
            var payload = vault.Seal($"history-{job.Id}-{view.VmId}", JsonSerializer.Serialize(history));
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO MachineHistory VALUES ({job.Id}, {view.VmId}, {payload})
                ON CONFLICT(JobId, VmId) DO UPDATE SET Payload = excluded.Payload
                """);
        }
        await db.Database.ExecuteSqlAsync($"DELETE FROM MachineEdits WHERE JobId = {job.Id}");
        var acknowledged = job.Status == "Config paused";
        if (view.Pending?.Rollback is { } target)
            await Audit.Write(db, acknowledged ? "admin" : "system:configuration", acknowledged ? "Approval" : "Lifecycle",
                acknowledged ? $"{view.Name} · label rollback to {target.ShortDigest} · {outcome}" : $"{view.Name} · {outcome}", job.Id);
        job.Status = "Complete";
        job.Step = $"{view.Name} · {outcome}";
        job.Error = null;
        job.Record(job.Step);
        await db.SaveChangesAsync();
        await tx.CommitAsync();
    }
}

internal sealed class MachineConfig(ITools tools, Dispatcher dispatcher, Vault vault, Scratch scratch)
{
    internal async Task<MachineView> Inspect(Store db, Job job, string? vmId, CancellationToken ct, bool apply = false)
    {
        UpgradeIntent.Validate(job);
        var pending = await MachineLedger.Pending(db, vault, job.Id);
        var connection = vault.Read(await db.Admins.SingleAsync(ct), job.Plan.VCenter);
        var nodes = await dispatcher.UpgradeNodes(job, connection, ct);
        var node = nodes.SingleOrDefault(n => n.Id == (pending?.VmId ?? vmId)) ?? throw new SafeError("Choose a recorded VM.");
        var history = await MachineLedger.Read(db, vault, job, node);
        var path = Directory.CreateDirectory(Path.Combine(scratch.Root, "talos-job-config-" + Guid.NewGuid().ToString("N"))).FullName;
        string[] target = ["--talosconfig", "talosconfig", "-n", node.Ip!, "-e", nodes.First(n => n.Control).Ip!];
        async Task<string> Run(string[] command)
        {
            var result = await tools.Run("talosctl", [.. command, .. target], ct, cwd: path, seconds: 25);
            if (result.Code != 0) throw new SafeError("Talos command failed. Check API access, configuration validity and support for no-reboot changes.");
            return result.Output;
        }
        async Task<MachineSnapshot> Read(string id)
        {
            var output = await Run(["get", "machineconfig", id, "--output", "yaml"]);
            var document = LimitedYaml.Load(output).Documents.Single().RootNode;
            var body = ((YamlScalarNode)document["spec"]).Value!;
            return MachineSnapshot.Read(body, job.Plan, node);
        }
        async Task<MachineSnapshot> Stable()
        {
            var active = await Read("v1alpha1");
            if (active.Digest != (await Read("persistent")).Digest)
                throw new SafeError("Active and persistent Talos configurations differ. Resolve staged or temporary changes first.");
            return active;
        }
        try
        {
            await File.WriteAllTextAsync(Path.Combine(path, "talosconfig"), vault.Open("talosconfig-" + job.Id, job.Talosconfig!), ct);
            var current = await Stable();
            if (apply)
            {
                if (pending == null) throw new SafeError("Missing machine change request.");
                var changes = pending.Review(current, history);
                var patch = MachineEdit.Patch(changes);
                await File.WriteAllTextAsync(Path.Combine(path, "patch.json"), patch, ct);
                string[] args = ["patch", "machineconfig", "--mode", "no-reboot", "--patch-file", "patch.json"];
                await Run([.. args, "--dry-run"]);
                if ((await Stable()).Digest != pending.Before) throw new SafeError("Configuration changed during validation.");
                await Run(args);
                var after = await Stable();
                MachineEdit.Verify(current, after, changes);
                current = after;
            }
            return new(node.Id!, node.Name, current, history, pending);
        }
        finally { Directory.Delete(path, true); }
    }
}
