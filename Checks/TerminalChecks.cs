using Manager;

internal static class TerminalChecks
{
    internal const string Config = """
        apiVersion: v1
        kind: Config
        clusters:
        - name: fixture
          cluster:
            server: http://127.0.0.1:15097
        contexts:
        - name: fixture
          context:
            cluster: fixture
            user: test
        current-context: fixture
        users:
        - name: test
          user: {}
        """;

    internal static async Task Clients(string root)
    {
        foreach (var name in new[] { "flux", "argocd" })
        {
            var binary = await Toolchain.Current.GitOpsClient(name, default, root);
            var result = await Tools.Execute(binary, name, name == "flux" ? ["version", "--client"] :
                ["version", "--client", "--short"], default, cwd: root);
            var expected = Path.GetFileName(Path.GetDirectoryName(binary));
            if (result.Code != 0 || !result.Output.Contains("v" + expected))
                throw new Exception($"Unexpected {name} client version.");
            File.Delete(binary);
            await File.WriteAllTextAsync(binary, "changed");
            try
            {
                await Toolchain.Current.GitOpsClient(name, default, root);
                throw new Exception("Altered GitOps tool accepted.");
            }
            catch (SafeError ex) when (ex.Message.Contains("SHA-256")) { }
            Console.WriteLine($"PASS {name} {expected} installation, version and tamper rejection");
        }
    }

    internal static void Run()
    {
        foreach (var line in TerminalCommand.Examples.Concat(["kubectl get pods -n default -o wide -w", "helm list -n example"]))
            if (TerminalCommand.Parse(line) == null) throw new Exception("Rejected allowed terminal command.");
        foreach (var line in new[] {
            "kubectl -n flux-system get secrets", "kubectl -n flux-system get pods -A",
            "kubectl -n ns get deployments,statefulsets,pods,secrets", "kubectl -n ns get pods,secrets",
            "kubectl -n ns get applications.argoproj.io x -o json", "kubectl --namespace --server get pods",
            "kubectl get secrets", "kubectl get pods -o yaml", "kubectl get pods --server https://example.invalid",
            "kubectl get pods -n --kubeconfig", "kubectl get pods; echo", "kubectl get pods | cat", "kubectl get pods\nwhoami",
            "kubectl get pods -o wide -o json", "kubectl get --raw /", "kubectl exec pod", "kubectl config view",
            "kubectl plugin list", "talosctl get machineconfig", "talosctl services -n other", "helm list --kube-token token",
            "govc about -k", "govc vm.destroy test", "govc env", "litestream restore", "flux reconcile", "argocd app sync",
            "sh", "/bin/sh -c test" })
            if (TerminalCommand.Parse(line) != null) throw new Exception("Unexpected terminal capability.");
        foreach (var resource in new[] { "kustomizations.kustomize.toolkit.fluxcd.io", "gitrepositories.source.toolkit.fluxcd.io", "applications.argoproj.io" })
        {
            var command = TerminalCommand.Parse($"kubectl -n example get {resource} demo-bootstrap");
            if (command?.Target != TerminalTarget.Cluster || command.Label != $"kubectl get {resource}" ||
                !command.Args.SequenceEqual(["get", "-n", "example", resource, "demo-bootstrap"]))
                throw new Exception("GitOps inspection failed to scope arguments or redact audit metadata.");
        }
        if (TerminalCommand.Parse("kubectl --namespace example get deployments,statefulsets,pods") == null)
            throw new Exception("Controller inspection rejected.");
        if (TerminalCommand.Parse("kubectl get pods sample -n namespace")?.Label != "kubectl get pods")
            throw new Exception("User arguments entered terminal audit metadata.");
        Console.WriteLine("PASS terminal allowlist, target restrictions and audit argument exclusion");
    }
}
