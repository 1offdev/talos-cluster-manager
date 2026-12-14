using System.Text.Json;

namespace Manager;

public sealed partial class Dispatcher
{
    private Dictionary<string, string> LoadGenerated(Job job) => job.Generated == null ? [] :
        JsonSerializer.Deserialize<Dictionary<string, string>>(vault.Open($"job-{job.Id}", job.Generated))!;

    private void StoreGenerated(Job job, string file, string? text)
    {
        var files = LoadGenerated(job);
        if (text == null) files.Remove(file);
        else files[file] = text;
        job.Generated = vault.Seal($"job-{job.Id}", JsonSerializer.Serialize(files));
    }

    private async Task RotateClients(Job job, string dir, Node[] nodes, CancellationToken ct)
    {
        if (job.Secrets == null || job.Plan.Imported)
            throw new SafeError("Only managed clusters with saved cluster secrets can issue new client credentials.");
        // Generate a fresh Talos client from the original CA, even when the
        // previous client expired. Never inject regenerated machine configs.
        await talos.Generate(dir, job.Plan, vault.Open($"job-{job.Id}", job.Secrets), ct);
        foreach (var file in Directory.EnumerateFiles(dir, "*.yaml"))
            File.Delete(file);

        // The Talos server issues a fresh Kubernetes client on each request.
        // Authenticate with both replacements and verify membership before
        // committing either artifact in the same transaction as job success.
        await talos.Ready(dir, job.Plan, nodes, ct);
        var nextTalos = await File.ReadAllTextAsync(Path.Combine(dir, "talosconfig"), ct);
        var nextKube = await File.ReadAllTextAsync(Path.Combine(dir, "kubeconfig"), ct);
        var talosKey = "talosconfig-" + job.Id;
        var kubeKey = "kubeconfig-" + job.Id;
        if (string.IsNullOrWhiteSpace(nextTalos) || string.IsNullOrWhiteSpace(nextKube) ||
            nextTalos == vault.Open(talosKey, job.Talosconfig!) || nextKube == vault.Open(kubeKey, job.Kubeconfig!))
            throw new SafeError("Both replacement credentials must be new. Existing downloads remain available.");
        var sealedTalos = vault.Seal(talosKey, nextTalos);
        var sealedKube = vault.Seal(kubeKey, nextKube);
        StoreGenerated(job, "talosconfig", nextTalos);
        job.Talosconfig = sealedTalos;
        job.Kubeconfig = sealedKube;
    }
}
