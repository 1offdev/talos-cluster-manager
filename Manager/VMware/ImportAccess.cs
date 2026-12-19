using System.Text;
using System.Text.Json;

namespace Manager;

// govc -json reports SOAP faults on stderr. Never retain the fault, entity names,
// request data or localized messages. Only project recognized privilege IDs.
internal static class ImportAccess
{
    internal const string Denied = "vCenter denied OVA import";
    private static readonly string[] Known = [.. VCenterSetup.Roles.Values.SelectMany(v => v).Distinct(),
        "System.Read", "System.View", "Datastore.Browse", "Datastore.FileManagement", "Resource.CreatePool",
        "VirtualMachine.Config.AddExistingDisk", "VirtualMachine.Config.AddRemoveDevice", "VirtualMachine.Config.Settings",
        "VirtualMachine.Config.Resource", "VirtualMachine.Config.SwapPlacement", "VirtualMachine.Config.ChangeTracking",
        "VirtualMachine.Config.RawDevice", "VirtualMachine.Config.HostUSBDevice", "VirtualMachine.Config.EditDevice",
        "VirtualMachine.Provisioning.DeployTemplate", "VirtualMachine.Provisioning.DiskRandomAccess",
        "VirtualMachine.Inventory.CreateFromExisting", "VApp.ApplicationConfig", "VApp.Create", "VApp.ResourceConfig",
        "Cryptographer.EncryptNew", "Cryptographer.RegisterHost", "StorageProfile.View", "StorageProfile.Update"];

    internal static string[] KnownIds(string? error) => string.IsNullOrEmpty(error) ? [] :
        Known.Where(id => error.Contains(id, StringComparison.Ordinal)).ToArray();

    private static IEnumerable<string> Privileges(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in value.EnumerateArray())
                foreach (var id in Privileges(item)) yield return id;
        }
        if (value.ValueKind != JsonValueKind.Object) yield break;
        foreach (var field in value.EnumerateObject())
        {
            if (field.Name is "privilegeId" or "privilegeIds")
            {
                if (field.Value.ValueKind == JsonValueKind.String && Known.Contains(field.Value.GetString()))
                    yield return field.Value.GetString()!;
                if (field.Value.ValueKind == JsonValueKind.Array)
                    foreach (var item in field.Value.EnumerateArray())
                        if (item.ValueKind == JsonValueKind.String && Known.Contains(item.GetString())) yield return item.GetString()!;
            }
            else foreach (var id in Privileges(field.Value)) yield return id;
        }
    }

    internal static string? Failure(string error)
    {
        bool Has(string text) => error.Contains(text, StringComparison.OrdinalIgnoreCase);
        if (Has("permission denied") && (Has("open ") || Has("stat ") || Has("dial tcp")))
            return "The manager host denied file or network access during OVA import. Check the manager process permissions and OVA cache.";
        if (!Has("permission") && !Has("privilege") && !Has("access denied")) return null;
        try
        {
            using var doc = JsonDocument.Parse(error);
            var ids = Privileges(doc.RootElement).Distinct().ToArray();
            if (ids.Length > 0) return $"{Denied}. Missing privileges reported by vCenter — {string.Join(", ", ids)}. Check the affected object's effective permissions in vCenter.";
        }
        catch (JsonException) { /* Some govc failures only have plain text. */ }
        return $"{Denied}. No recognized privilege ID was returned. Inspect the failed Deploy OVF template task in vCenter and check the folder, pool, datastore and network permissions.";
    }

    internal static string[] RecentPrivileges(string json)
    {
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(json), new JsonReaderOptions { AllowMultipleValues = true });
        var ids = new HashSet<string>();
        while (reader.Read())
        {
            using var page = JsonDocument.ParseValue(ref reader);
            foreach (var task in page.RootElement.GetProperty("tasks").EnumerateArray())
                if (task.GetProperty("state").GetString() == "error" && task.TryGetProperty("error", out var fault))
                    ids.UnionWith(Privileges(fault));
        }
        return [.. ids.Order()];
    }
}

public sealed partial class Vmware : IImportInspection
{
    public async Task<string[]> InspectMissingImport(Connection connection, Plan target, Node node, CancellationToken ct)
    {
        var vc = new Govc(tools, connection, ct);
        var p = target.ForNode(node);
        Datacenter(p, await vc.Instance());
        var folder = await vc.Read(p.Folder, "name", "childEntity");
        if (folder.Text("name") == "" || p.Folder == target.Folder?.Id && folder.Text("name") != target.Folder.Name)
            throw new SafeError("Cannot confirm the original VM folder. Check its identity and permissions.");
        await CheckPermissions(vc, p, false);
        var recent = new HashSet<string>();
        foreach (var scope in new[] { p.Folder, p.Pool })
        {
            var tasks = await vc.Run(["tasks", "-json", "-b", "24h", "-r", "-s", "queued", "-s", "running", scope]);
            if (Govc.HasPendingTasks(tasks))
                throw new SafeError("Tasks are still active in the folder or resource pool. Wait for completion and review again.");
            var failed = await vc.Run(["tasks", "-json", "-b", "24h", "-r", "-s", "error", scope]);
            recent.UnionWith(ImportAccess.RecentPrivileges(failed));
        }
        if (await Find(connection, target, node, ct) != null)
            throw new SafeError("A matching VM exists. Use Retry deployment to verify and adopt it.");
        return [.. recent.Order()];
    }
}
