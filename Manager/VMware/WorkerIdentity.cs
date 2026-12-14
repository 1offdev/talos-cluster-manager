namespace Manager;

public interface IWorkerIdentity
{
    Task<Guid?> OfflineUuid(Connection connection, Plan plan, Node worker, CancellationToken ct);
}

public sealed partial class Vmware : IWorkerIdentity
{
    public async Task<Guid?> OfflineUuid(Connection connection, Plan plan, Node worker, CancellationToken ct)
    {
        if (worker.Control || worker.Id == null || worker.DiskIdentity == null)
            throw new SafeError("A recorded worker VM and disk are required.");
        var vc = new Govc(tools, connection, ct);
        Datacenter(plan.Placement, await vc.Instance());
        var placement = plan.Target().ForNode(worker);
        var current = await vc.Read(worker.Id, [.. ObservationFields, "config.uuid"]);
        var observed = Observe(current, worker, placement, plan.Vip);
        if (worker.Mac != null && worker.Mac != observed.Mac)
            throw new SafeError("The worker network adapter changed.");
        if (current.Text("runtime.powerState") == "poweredOn") return null;
        if (current.Text("runtime.powerState") != "poweredOff" ||
            !Guid.TryParse(current.Text("config.uuid"), out var uuid) || uuid == Guid.Empty)
            throw new SafeError("Confirm the worker is powered off and exposes a unique VM BIOS UUID.");
        return uuid;
    }
}
