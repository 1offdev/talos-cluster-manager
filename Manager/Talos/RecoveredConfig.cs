using System.Text.Json;

namespace Manager;

internal static class RecoveredConfig
{
    // Decode locally without contacting Kubernetes or flattening file references.
    // Only inline mTLS material can enter the recovered kubeconfig.
    internal static async Task<string> Restrict(ITools tools, string dir, Plan plan, CancellationToken ct, bool discover = false)
    {
        var result = await tools.Run("kubectl", ["--kubeconfig", "kubeconfig", "config", "view", "--raw", "--minify", "-o", "json"], ct, cwd: dir);
        const string invalid = "Recovery requires a single Kubernetes context with inline CA and client certificates and an IPv4 API VIP on port 6443 matching the cluster.";
        if (result.Code != 0) throw new SafeError(invalid);
        try
        {
            using var doc = JsonDocument.Parse(result.Output);
            var root = doc.RootElement;
            var cluster = root.GetProperty("clusters").EnumerateArray().Single().GetProperty("cluster");
            var user = root.GetProperty("users").EnumerateArray().Single().GetProperty("user");
            var server = cluster.GetProperty("server").GetString()?.TrimEnd('/');
            if (!Uri.TryCreate(server, UriKind.Absolute, out var uri) || server != $"https://{uri.Host}:6443" ||
                (!discover && uri.Host != plan.Vip) ||
                cluster.EnumerateObject().Any(p => p.Name is not ("server" or "certificate-authority-data")) ||
                user.EnumerateObject().Any(p => p.Name is not ("client-certificate-data" or "client-key-data")))
                throw new SafeError(invalid);
            if (uri.HostNameType != UriHostNameType.IPv4) throw new SafeError(invalid);
            VipPool.Validate(uri.Host);
            foreach (var key in new[] { "certificate-authority-data", "client-certificate-data", "client-key-data" })
                if ((key == "certificate-authority-data" ? cluster : user).GetProperty(key).GetBytesFromBase64().Length == 0)
                    throw new SafeError(invalid);
            var name = plan.Name;
            var clean = new Dictionary<string, object>
            {
                ["apiVersion"] = "v1",
                ["kind"] = "Config",
                ["current-context"] = name,
                ["clusters"] = new[] { new { name, cluster } },
                ["users"] = new[] { new { name, user } },
                ["contexts"] = new[] { new { name, context = new { cluster = name, user = name } } }
            };
            await File.WriteAllTextAsync(Path.Combine(dir, "kubeconfig"), JsonSerializer.Serialize(clean), ct);
            return uri.Host;
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException or JsonException or FormatException)
        {
            throw new SafeError(invalid);
        }
    }
}
