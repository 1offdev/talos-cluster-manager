using System.Text.Json;

namespace Manager;

internal interface IControlPlane
{
    Task<EtcdReport> Voters(string dir, Node[] controls, CancellationToken ct);
    Task CheckRemoval(string dir, Plan plan, MaintenanceNode victim, Guid uuid, CancellationToken ct);
    Task ResetControl(string dir, Node victim, CancellationToken ct);
    Task SetEndpoints(string dir, Node[] controls, CancellationToken ct);
}

public sealed partial class TalosEngine : IControlPlane
{
    // Compare the entire membership reported by each server, not just the
    // health of reachable servers. Unknown or learner members block changes.
    internal static EtcdReport VerifyVoters(Node[] controls, string status, string membership)
    {
        var report = ObservationMonitor.ParseEtcd(status, controls);
        if (!report.Converged || report.Members.Any(m => m.Index <= 0 || m.Term <= 0 || m.Applied != m.Index))
            throw new SafeError("etcd must have one leader, healthy voting members and no unapplied entries. Check etcd status.");
        var expected = controls.SelectMany(n => report.Members.Select(m => (n.Ip!, m.Id))).ToHashSet();
        foreach (var line in membership.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (fields is ["NODE", "ID", "HOSTNAME", "PEER", "URLS", "CLIENT", "URLS", "LEARNER"]) continue;
            if (fields is not [_, _, _, _, _, "false"] || !expected.Remove((fields[0], fields[1])))
                throw new SafeError("Unexpected etcd member or learner. Verify membership on every control plane.");
        }
        if (expected.Count != 0) throw new SafeError("One or more control planes did not confirm all expected etcd voters.");
        return report;
    }

    public async Task<EtcdReport> Voters(string dir, Node[] controls, CancellationToken ct)
    {
        var targets = ObservationMonitor.Targets(controls, controls);
        async Task<string> Read(string command)
        {
            var result = await tools.Run("talosctl", ["etcd", command, .. targets], ct, cwd: dir, seconds: 45);
            if (result.Code != 0) throw new SafeError("Cannot verify etcd membership. Check Talos access to every control plane.");
            return result.Output;
        }
        return VerifyVoters(controls, await Read("status"), await Read("members"));
    }

    public async Task CheckRemoval(string dir, Plan plan, MaintenanceNode victim, Guid uuid, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(await KubernetesCommand(dir, plan,
            ["get", "csidriver/csi.vsphere.vmware.com", "--ignore-not-found", "-o", "name"], 30, ct)))
            throw new SafeError("The vSphere CSI driver requires three control planes. Keep this cluster highly available.");
        var json = await KubernetesCommand(dir, plan, ["get", "node", victim.Identity.Name, "-o", "json"], 30, ct);
        using var doc = JsonDocument.Parse(json);
        var info = doc.RootElement.GetProperty("status").GetProperty("nodeInfo");
        if (Identity(doc.RootElement) != victim.Identity || info.GetProperty("bootID").GetGuid() != victim.Boot ||
            !Guid.TryParse(info.GetProperty("systemUUID").GetString(), out var observed) || observed != uuid || uuid == Guid.Empty)
            throw new SafeError("The Kubernetes UID, boot ID or BIOS UUID changed. Verify control-plane VM ownership.");
    }

    // v1.14.8 graceful reset asks etcd to remove the voter before wiping
    // the system disk. Never attempt a forced removal or restart the VM.
    public Task ResetControl(string dir, Node victim, CancellationToken ct) =>
        Require(dir, ["reset", .. Target(victim.Ip!), "--graceful=true", "--reboot=false",
            "--wipe-mode=system-disk", "--wait=true", "--timeout=15m"],
            "Talos did not confirm graceful reset. Verify shutdown and etcd membership manually.", ct, 960);

    public Task SetEndpoints(string dir, Node[] controls, CancellationToken ct) =>
        Require(dir, ["--talosconfig", "talosconfig", "config", "endpoint", .. controls.Select(n => n.Ip!)],
            "Could not save updated Talos endpoints. Verify the client configuration.", ct);
}
