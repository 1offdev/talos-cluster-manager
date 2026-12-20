using System.Text.RegularExpressions;

namespace Manager;

public sealed partial class Vmware
{
    internal static void VerifyParent(Placement parent)
    {
        var root = Environment.GetEnvironmentVariable("TALOS_MANAGER_VM_ROOT");
        if (!string.IsNullOrEmpty(root) && parent.Folder != root)
            throw new SafeError("Parent VM folder is outside the configured TALOS_MANAGER_VM_ROOT. Verify the selected folder ID.");
    }

    private static void ValidateFolder(string name)
    {
        if (!Regex.IsMatch(name, @"\A[\p{L}\p{N}_-][\p{L}\p{N} ._-]{0,79}\z") || name != name.Trim())
            throw new SafeError("Use a single VM folder name of 1–80 letters, numbers, spaces, dots, underscores or hyphens. Start with a letter, number, underscore or hyphen.");
    }

    public async Task<ClusterFolder> Folder(Connection c, Placement parent, string name, CancellationToken ct)
    {
        VerifyParent(parent);
        ValidateFolder(name);
        var vc = new Govc(tools, c, ct);
        var dc = Datacenter(parent, await vc.Instance());
        await CheckScope(vc, c, parent, null, ct);
        var folders = await vc.List("f", dc, "name", "parent");
        var matches = folders.Where(x => x.Ref("parent") == parent.Folder &&
            string.Equals(x.Text("name"), name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (matches.Length == 0) return new(name);
        if (matches.Length != 1 || matches[0].Text("name") != name)
            throw new SafeError("A similar folder already exists. Match its exact spelling or choose another name.");
        var folder = await vc.Read(matches[0].Id, "childEntity", "name", "parent");
        if (folder.Ref("parent") != parent.Folder || folder.Text("name") != name)
            throw new SafeError("The VM folder changed during inspection. Refresh inventory.");
        return new(name, folder.Id, folder.Items("childEntity").Any());
    }

    public async Task CreateFolder(Connection c, Placement parent, string name, CancellationToken ct)
    {
        VerifyParent(parent);
        ValidateFolder(name);
        var vc = new Govc(tools, c, ct);
        var dc = Datacenter(parent, await vc.Instance());
        await CheckScope(vc, c, parent, null, ct);
        await vc.Run(["folder.create", "-dc", dc, parent.Folder + "/" + name]);
    }
}
