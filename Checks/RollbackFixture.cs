using Manager;

sealed partial class Fixture : ITalosRollback
{
    internal List<string> Rollbacks { get; } = [];
    internal List<string> Drains { get; } = [];
    internal List<string> Restored { get; } = [];
    internal bool UnrelatedReboot;

    public Task<Guid> Boot(string dir, Node node, Node[] nodes, CancellationToken ct)
    {
        if (Failure == "schematic-retry" && Upgrades.Count == 4 && node.Name == "node-4")
        {
            Failure = "";
            throw new TalosReadUnavailable("Schematic not available.");
        }
        if (Failure == "wrong-image" && Upgrades.Count == 1)
            throw new SafeError("Unexpected schematic.");
        var index = UnrelatedReboot ? 4 : Rollbacks.Contains(node.Name) ? 3 :
            Versions.GetValueOrDefault(node.Name) switch { TalosEngine.Version => 2, "v1.14.6" => 5, _ => 1 };
        return Task.FromResult(new Guid(index, 0, 0, new byte[8]));
    }

    public Task<KubernetesIdentity> CheckDrain(string dir, Plan plan, Node node, Node[] nodes, Guid boot, bool recovery, CancellationToken ct)
    {
        if (Failure == "quorum") throw new SafeError("Check quorum.");
        if (Failure == "post" && !recovery) throw new Exception("Expected recovery");
        return Task.FromResult(new KubernetesIdentity(node.Name, "uid"));
    }

    public Task Drain(string dir, Plan plan, KubernetesIdentity identity, CancellationToken ct)
    {
        Drains.Add(identity.Name);
        if (Failure == "drain") throw new TimeoutException("sensitive-value");
        return Task.CompletedTask;
    }

    public async Task Rollback(string dir, Node node, Node[] nodes, CancellationToken ct)
    {
        if (Rollbacks.Contains(node.Name)) throw new Exception("Repeated rollback");
        Rollbacks.Add(node.Name);
        if (Failure == "interrupted") await Task.Delay(Timeout.Infinite, ct);
        if (Failure == "noentry") throw new SafeError("No fallback");
        Versions[node.Name] = "v1.14.7";
        if (Failure == "lost-rollback") throw new TimeoutException("sensitive-value");
        if (Failure == "post") Failure = "";
        if (UpgradeDelay > 0) await Task.Delay(UpgradeDelay, ct);
    }

    public Task RestoreScheduling(string dir, Plan plan, Node node, KubernetesIdentity identity, Guid boot, CancellationToken ct)
    {
        if (identity.Name != node.Name) throw new Exception("Wrong node uncordoned");
        Restored.Add(node.Name);
        return Task.CompletedTask;
    }
}
