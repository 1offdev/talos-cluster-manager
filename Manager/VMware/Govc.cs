using System.Text;
using System.Text.Json;

namespace Manager;

// govc collect -type emits a stream of object updates. Single-object queries
// emit an array of properties. Normalize both forms without logging raw JSON.
internal sealed class ManagedObject(string id, JsonElement properties)
{
    public string Id { get; } = id;
    public static string Reference(JsonElement value) =>
        $"{value.GetProperty("type").GetString()}:{value.GetProperty("value").GetString()}";

    private readonly Dictionary<string, JsonElement> values = properties.ValueKind == JsonValueKind.Array
        ? properties.EnumerateArray().Where(p => p.TryGetProperty("val", out _))
            .ToDictionary(p => p.GetProperty("name").GetString()!, p => p.GetProperty("val"))
        : [];

    public string Text(string key) => values.GetValueOrDefault(key).ToString();
    // configurationEx is declared on ComputeResource. Cluster fields belong to its runtime subtype.
    public bool DrsEnabled()
    {
        if (values.GetValueOrDefault("configurationEx") is { ValueKind: JsonValueKind.Object } config &&
            config.TryGetProperty("drsConfig", out var drs) && drs.ValueKind == JsonValueKind.Object &&
            drs.TryGetProperty("enabled", out var enabled) && enabled.ValueKind is JsonValueKind.True or JsonValueKind.False)
            return enabled.GetBoolean();
        throw new SafeError("vCenter did not report the cluster DRS setting. Check cluster configuration visibility or use an existing pool without host separation.");
    }

    public long Number(string key) => values.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.Number
        ? v.GetInt64() : throw new SafeError($"vCenter did not report {key}. Check inventory visibility and host health.");
    public string Ref(string key) => values.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.Object
        ? Reference(v) : "";
    public IEnumerable<JsonElement> Items(string key) =>
        values.TryGetValue(key, out var v) && v.ValueKind == JsonValueKind.Object &&
        v.TryGetProperty("_value", out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray() : [];
    public JsonElement[] CheckedItems(string key)
    {
        if (!values.TryGetValue(key, out var obj) || obj.ValueKind != JsonValueKind.Object ||
            !obj.TryGetProperty("_value", out var items) || items.ValueKind is not (JsonValueKind.Array or JsonValueKind.Null))
            throw new SafeError($"Cannot verify {key}. Check inventory visibility before cleanup.");
        return items.ValueKind == JsonValueKind.Null ? [] : items.EnumerateArray().ToArray();
    }
    public string[] CheckedRefs(string key) => CheckedItems(key).Select(Reference).ToArray();
    public IEnumerable<string> Refs(string key) => Items(key).Select(Reference);
    public Resource Resource => new(Id, Text("name"));
}

internal sealed class Govc(ITools tools, Connection c, CancellationToken ct)
{
    public async Task<string> Run(string[] args, int seconds = 40, string? input = null)
    {
        if (!Uri.TryCreate(c.Url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.UserInfo != "" || uri.Query != "" || uri.Fragment != "" || uri.AbsolutePath is not ("/" or "/sdk"))
            throw new SafeError("Enter an HTTPS vCenter host with optional port. Use the separate credential fields.");
        if (string.IsNullOrWhiteSpace(c.Username) || string.IsNullOrEmpty(c.Password))
            throw new SafeError("Enter a vCenter username and password.");

        Dictionary<string, string> env = new()
        {
            ["GOVC_URL"] = uri.GetLeftPart(UriPartial.Authority) + "/sdk",
            ["GOVC_USERNAME"] = c.Username,
            ["GOVC_PASSWORD"] = c.Password,
            ["GOVC_PERSIST_SESSION"] = "false",
            ["GOVC_INSECURE"] = "false"
        };
        string? ca = null;
        try
        {
            var proxy = VCenterTls.SandboxProxy();
            if (!string.IsNullOrWhiteSpace(c.CaPem))
            {
                var pem = VCenterTls.Normalize(c.CaPem);
                ca = Path.GetTempFileName();
                await File.WriteAllTextAsync(ca, pem, ct);
                env["GOVC_TLS_CA_CERTS"] = ca;
                if (proxy != null) VCenterTls.UseOriginCertificate(env, uri);
            }
            var result = await tools.Run("govc", args, ct, env, seconds: seconds, input: input);
            if (result.Code == 0)
                return result.Output;

            // stderr can contain request data. Only translate known failure categories.
            bool Has(string fragment) => result.Error.Contains(fragment, StringComparison.OrdinalIgnoreCase);
            if (args[0] is "sso.user.ls" or "sso.user.id")
                throw new DirectoryReadFailure(args[0], result);
            if (args[0] == "import.ova" && ImportAccess.Failure(result.Error) is { } failure)
                throw new SafeError(failure);
            if (VCenterTls.Explain(result.Error) is { } reason)
            {
                if (proxy != null && args[0] == "about" && (Has("EOF") || Has("502 Bad Gateway") || Has("504 Gateway Timeout")))
                    reason = await VCenterTls.DiagnoseGateway(uri, proxy, ct) ?? reason;
                throw new SafeError(reason);
            }
            if (args[0] == "collect" && (Has("InvalidProperty") || Has("invalid property") || Has("not a valid property")))
                throw new SafeError("vCenter rejected an inventory property. Check vSphere and govc compatibility.");
            if (args[0] == "collect" && (Has("ManagedObjectNotFound") || Has("not found") || Has("has already been deleted")))
                throw new SafeError("Inventory object missing or inaccessible. Reload placement and check visibility.");
            if (Has("password") || Has("InvalidLogin"))
                throw new SafeError("vCenter rejected the credentials. Check the account and SSO domain.");
            if (Has("permission") || Has("privilege"))
                throw new SafeError("vCenter denied access. Check effective privileges and inheritance on the selected inventory.");
            if (Has("502") || Has("connect") || Has("no such host") || Has("timeout"))
                throw new SafeError("vCenter is unreachable. Check DNS, sandbox network access and the HTTPS endpoint.");
            if (args[0] == "collect")
                throw new SafeError($"govc collect exited with code {result.Code}. Refresh inventory and check the selected object's visibility.");
            throw new SafeError($"govc {args[0]} failed. Check vCenter tasks and events, placement, connectivity and permissions before retrying.");
        }
        finally
        {
            if (ca != null) File.Delete(ca);
        }
    }

    public async Task WaitForIdle(string id, string name, TimeSpan timeout)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(timeout);
        var probe = new Govc(tools, c, limit.Token);
        try
        {
            while (true)
            {
                limit.Token.ThrowIfCancellationRequested();
                var json = await probe.Run(["tasks", "-json", "-b", "24h", "-s", "queued", "-s", "running", id]);
                if (!HasPendingTasks(json)) return;
                await Task.Delay(TimeSpan.FromSeconds(5), limit.Token);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && limit.IsCancellationRequested)
        {
            throw new SafeError($"Timed out waiting for pending tasks on {name}. Check Recent Tasks for this VM in vCenter before retrying.");
        }
    }

    // govc scopes by VM and state and may emit several JSON pages or no output.
    internal static bool HasPendingTasks(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(json), new JsonReaderOptions { AllowMultipleValues = true });
        while (reader.Read())
        {
            var page = JsonSerializer.Deserialize<JsonElement>(ref reader);
            if (!page.TryGetProperty("tasks", out var tasks) || tasks.ValueKind != JsonValueKind.Array)
                throw new SafeError("Cannot confirm VM task status. Check vCenter task visibility before retrying.");
            foreach (var task in tasks.EnumerateArray())
                if (task.GetProperty("state").GetString() is not ("success" or "error")) return true;
        }
        return false;
    }

    public async Task<string> Instance()
    {
        var about = JsonSerializer.Deserialize<JsonElement>(await Run(["about", "-json"])).GetProperty("about");
        if (about.GetProperty("apiType").GetString() != "VirtualCenter" ||
            !about.TryGetProperty("instanceUuid", out var id) || !Guid.TryParse(id.GetString(), out var uuid))
            throw new SafeError("Connect to a vCenter Server with an instance UUID.");
        return uuid.ToString();
    }

    private async Task<string> Collect(string kind, string[] target, string[] keys)
    {
        try { return await Run(["collect", "-json", .. target, .. keys]); }
        catch (SafeError e)
        {
            // Property names are application constants. Never echo supplied identifiers or stderr.
            var resource = kind switch
            {
                "d" or "Datacenter" => "datacenter",
                "r" or "ComputeResource" or "ClusterComputeResource" => "compute resource",
                "f" or "Folder" => "folder",
                "p" or "ResourcePool" => "resource pool",
                "s" or "Datastore" => "datastore",
                "n" or "Network" or "DistributedVirtualPortgroup" => "network",
                "w" => "distributed switch",
                "m" or "VirtualMachine" => "virtual machine",
                _ => "inventory"
            };
            throw new SafeError($"{e.Message} Failed {resource} lookup ({string.Join(", ", keys)}).");
        }
    }

    public async Task<ManagedObject> Read(string id, params string[] keys)
    {
        var json = await Collect(id.Split(':')[0], [id], keys);
        return new(id, JsonSerializer.Deserialize<JsonElement>(json));
    }

    public async Task<ManagedObject[]> List(string type, string root, params string[] keys)
    {
        var json = await Collect(type, ["-type", type, root], keys);
        var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(json), new JsonReaderOptions { AllowMultipleValues = true });
        List<ManagedObject> objects = [];
        while (reader.Read())
        {
            var obj = JsonSerializer.Deserialize<JsonElement>(ref reader);
            obj.TryGetProperty("changeSet", out var changes);
            objects.Add(new(ManagedObject.Reference(obj.GetProperty("obj")), changes));
        }
        return objects.ToArray();
    }
}
