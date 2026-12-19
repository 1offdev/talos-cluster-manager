namespace Manager;

internal interface IControlIdentity
{
    Task<Guid> ControlUuid(Connection connection, Plan plan, Node node, bool poweredOn, CancellationToken ct);
}

public sealed partial class Vmware : IControlIdentity
{
    public async Task<Guid> ControlUuid(Connection connection, Plan plan, Node node, bool poweredOn, CancellationToken ct)
    {
        if (!node.Control || node.Id == null || node.DiskIdentity == null || node.Mac == null)
            throw new SafeError("A verified control-plane VM, network adapter and disk are required.");
        var vc = new Govc(tools, connection, ct);
        Datacenter(plan.Placement, await vc.Instance());
        // talosctl --wait confirms services stopping. vCenter can report
        // poweredOn for a little longer while the shutdown finishes.
        if (!poweredOn)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromMinutes(2));
            var power = new Govc(tools, connection, limit.Token);
            try
            {
                while ((await power.Read(node.Id, "runtime.powerState")).Text("runtime.powerState") == "poweredOn")
                    await Task.Delay(TimeSpan.FromSeconds(5), limit.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new SafeError($"Waiting for {node.Name} to power off. Check the vCenter console before resuming.");
            }
        }
        var current = await vc.Read(node.Id, [.. ObservationFields, "config.uuid"]);
        var observed = Observe(current, node, plan.Target().ForNode(node), plan.Vip);
        if (observed.Mac != node.Mac || poweredOn && observed.Ip != node.Ip ||
            current.Text("runtime.powerState") != (poweredOn ? "poweredOn" : "poweredOff") ||
            !Guid.TryParse(current.Text("config.uuid"), out var uuid) || uuid == Guid.Empty)
            throw new SafeError($"Verify control-plane identity and power state for {node.Name} in vCenter.");
        return uuid;
    }
}
