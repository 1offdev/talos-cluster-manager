using Manager;

internal static class RecoveryChecks
{
    public static async Task Run(string root)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, "recovery")).FullName;
        var path = Path.Combine(dir, "kubeconfig");
        var plan = new Plan("example", "192.0.2.1", new(), Imported: true);
        var tools = new Tools();
        const string config = """
            apiVersion: v1
            kind: Config
            clusters:
            - name: demo
              cluster:
                server: https://192.0.2.1:6443
                certificate-authority-data: YWJj
            users:
            - name: demo
              user:
                client-certificate-data: YWJj
                client-key-data: YWJj
            contexts:
            - name: demo
              context:
                user: demo
                cluster: demo
            current-context: demo
            """;
        await File.WriteAllTextAsync(path, config);
        var empty = plan with { Vip = "" };
        if (await RecoveredConfig.Restrict(tools, dir, empty, default, discover: true) != plan.Vip)
            throw new Exception("Did not discover API VIP");
        foreach (var endpoint in new[] { "http://192.0.2.1:6443", "https://127.0.0.1:6443", "https://api.invalid:6443",
                     "https://192.0.2.1:443", "https://192.0.2.1:6443/path" })
        {
            await File.WriteAllTextAsync(path, config.Replace("https://192.0.2.1:6443", endpoint));
            try { await RecoveredConfig.Restrict(tools, dir, empty, default, discover: true); throw new Exception("Unsafe endpoint accepted"); }
            catch (SafeError) { }
        }
        await File.WriteAllTextAsync(path, config);
        await RecoveredConfig.Restrict(tools, dir, plan, default);
        await RecoveredConfig.Restrict(tools, dir, plan, default);
        foreach (var bad in new[] { config.Replace("192.0.2.1", "192.0.2.2"),
            config.Replace("client-key-data: YWJj", "client-key: /invalid"),
            config.Replace("client-key-data: YWJj", "exec: {command: invalid, apiVersion: client.authentication.k8s.io/v1, interactiveMode: Never}") })
        {
            await File.WriteAllTextAsync(path, bad);
            try { await RecoveredConfig.Restrict(tools, dir, plan, default); throw new Exception("Unsafe kubeconfig accepted"); }
            catch (SafeError) { }
        }
        Console.WriteLine("PASS local kubectl recovery validation, VIP, plugin and file reference rejection");
    }
}
