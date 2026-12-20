using System.Text.Json;

namespace Manager;

public sealed partial class Vmware
{
    public async Task<bool> CheckDestroy(Connection c, Plan plan, Node node, CancellationToken ct)
    {
        var vc = new Govc(tools, c, ct);
        Datacenter(plan.ForNode(node), await vc.Instance());
        await CheckScope(vc, c, plan.ForNode(node), plan.Folder?.Id, ct);
        if (node.Id == null) throw new SafeError("Cannot remove an unconfirmed VM.");
        var folder = await vc.Read(plan.ForNode(node).Folder, "name", "childEntity");
        if (folder.Text("name") == "") throw new SafeError("Cannot verify the original VM folder.");
        if (!folder.Refs("childEntity").Contains(node.Id))
        {
            // An empty inventory is valid after the last VM visible to a scoped account is removed.
            var ids = JsonSerializer.Deserialize<string[]>(await vc.Run(["find", "-json", "-i", "/", "-type", "m"])) ?? [];
            if (ids.Contains(node.Id) || await Find(c, plan, node, ct) != null)
                throw new SafeError($"Cannot confirm removal of {node.Name}. Verify the original VM ID and folder.");
            return false;
        }

        var current = await Inspect(vc, plan.ForNode(node), node);
        if (Disk(current).Bytes != plan.DiskSize(node) * GiB || current.Refs("datastore").Count() != 1)
            throw new SafeError($"Storage changed on {node.Name}. Verify its disk and datastore before teardown.");
        await Require(vc, await Roles(vc), node.Id, "VirtualMachine.Inventory.Delete", "VirtualMachine.Interact.PowerOff");
        return true;
    }

    public async Task Destroy(Connection c, Plan plan, Node node, CancellationToken ct)
    {
        if (!await CheckDestroy(c, plan, node, ct))
            throw new SafeError($"Cannot locate {node.Name}. Verify vCenter inventory and permissions.");
        var vc = new Govc(tools, c, ct);
        await vc.Run(["vm.destroy", node.Id!], 600);
        if (await CheckDestroy(c, plan, node, ct))
            throw new SafeError($"Could not confirm removal of {node.Name}. Inspect Recent Tasks before continuing.");
    }
}
