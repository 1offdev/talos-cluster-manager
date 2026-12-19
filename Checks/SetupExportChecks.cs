using System.Text.Json;
using Manager;

internal static class SetupExportChecks
{
    internal static async Task Run()
    {
        var connection = new Connection("https://vc.example.invalid/", "temporary-reader", "temporary-password", "");
        var setup = new VCenterSetup(new Paths(), connection, default);
        var parent = new Placement("11111111-1111-1111-1111-111111111111/Datacenter:dc-1", "ClusterComputeResource:c-1",
            "ResourcePool:pool-1", "Datastore:ds-1", "Network:n-1", "Folder:f-1");
        var request = new SetupRequest(parent, new("Managed", "Pool", ["Demo"], true), "svc-demo", false);
        // Names that look like script delimiters must round-trip as data, even across line boundaries.
        const string label = "network'''\nVCENTER_PYTHON\n'@\n</script> $(example)";
        var plan = new SetupPlan(request, "svc-demo@sso.example.invalid", "sso.example.invalid", null,
            [new("Demo", null, null)], [parent.Compute], [], ["DC", "Compute", "/DC/vm", "Resources", "Store (14 GiB free)", label], true, true);
        var scripts = await setup.Scripts(plan, readOnlyReview: true);
        foreach (var script in new[] { scripts.Govc, scripts.Powercli })
        {
            if (script.Contains(connection.Username) || script.Contains(connection.Password) ||
                script.Contains("network'''") || script.Contains("</script>") ||
                script.Split("\nVCENTER_PYTHON\n").Length > 2 || script.Split("\n'@").Length > 2)
                throw new Exception("Script exposed credentials or interpreted an inventory label as code.");
            var start = script.IndexOf("\n{\n", StringComparison.Ordinal);
            var end = script.IndexOf("\n}\n", start, StringComparison.Ordinal);
            using var data = JsonDocument.Parse(script[(start + 1)..(end + 2)]);
            var payload = data.RootElement;
            var labels = payload.GetProperty("layout").GetProperty("labels");
            if (labels[4].GetString() != "Store" || labels[5].GetString() != label ||
                !payload.GetProperty("readOnlyReview").GetBoolean() || payload.GetProperty("cleanup").ValueKind != JsonValueKind.Null)
                throw new Exception("Export changed the reviewed data.");
            foreach (var (role, required) in VCenterSetup.Roles)
                if (!payload.GetProperty("roles").GetProperty(role).EnumerateArray().Select(v => v.GetString()).SequenceEqual(required))
                    throw new Exception("Script privileges diverged from attended setup.");
        }
        Console.WriteLine("PASS credential-free script data, quoted inventory names and reviewed privileges");
    }

    private sealed class Paths : ITools
    {
        public Task<Result> Run(string tool, string[] args, CancellationToken ct, Dictionary<string, string>? env = null,
            string? cwd = null, int seconds = 120, string? input = null)
        {
            if (tool != "govc" || args is not ["ls", "-L", "-l", "-json", "Folder:f-1", "ResourcePool:pool-1"])
                throw new Exception("Only path inspection is expected during script generation.");
            return Task.FromResult(new Result(0, """
                {"elements":[{"Object":{"type":"Folder","value":"f-1"},"Path":"/DC/vm"},
                    {"Object":{"type":"ResourcePool","value":"pool-1"},"Path":"/DC/host/Compute/Resources"}]}
                """, ""));
        }
    }
}
