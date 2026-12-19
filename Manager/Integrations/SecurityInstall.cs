namespace Manager;

internal sealed partial class IntegrationInstaller
{
    private async Task InstallSecurityManifest(string path)
    {
        var ns = app.Namespace;
        if (app.Id == "kube-bench")
        {
            var labels = new Dictionary<string, string> { ["pod-security.kubernetes.io/enforce"] = "privileged" };
            await Create(new { apiVersion = "v1", kind = "Namespace", metadata = new { name = ns, labels } }, "assessment namespace");
            await Run("kubectl", ["create", "-f", path, "-n", ns], "Check admission for the kube-bench Job and its host mounts.");
            await Run("kubectl", ["wait", "--for=condition=Complete", "job/kube-bench", "-n", ns, "--timeout=300s"],
                "Assessment completion unconfirmed. Inspect the Job logs and verify host paths on Talos.", timeout: 320);
            return;
        }

        var existing = await Run("kubectl", ["get", "-f", path, "--ignore-not-found", "-o", "name"],
            "Cannot check existing admission controllers, definitions and roles.", timeout: 180);
        if (!string.IsNullOrWhiteSpace(existing))
            throw new SafeError($"Existing {app.Label} resources found. Review ownership before retrying.");
        await Run("kubectl", ["create", "-f", path], "Check admission, CRDs and roles for a partial installation.", timeout: 180);
        await Run("kubectl", ["rollout", "status", .. IntegrationProbe.Targets(app.Id, ""), "-n", ns, "--timeout=300s"],
            "Security controller rollout unconfirmed. Check deployments and pod events.", timeout: 320);
    }

    private async Task CheckSecurityChart()
    {
        if (app.Id == "sigstore")
        {
            var selected = await Run("kubectl", ["get", "namespace", "-l", "policy.sigstore.dev/include=true", "-o", "name"],
                "Cannot verify which namespaces would start enforcing image policies.");
            if (!string.IsNullOrWhiteSpace(selected))
                throw new SafeError("Namespaces already opt in to Sigstore. Review image admission policies before enabling the controller.");
        }
        if (app.Id == "spire")
        {
            const string defaults = @"jsonpath={range .items[*]}{.metadata.annotations.storageclass\.kubernetes\.io/is-default-class}{'\n'}{end}";
            var storage = await Run("kubectl", ["get", "storageclass", "-o", defaults], "Cannot check persistent storage for SPIRE.");
            if (storage.Split('\n').Count(v => v.Trim() == "true") != 1)
                throw new SafeError("SPIRE needs one default storage class for its server data. Verify persistent storage before installing.");
        }
        if (app.Id == "falco")
        {
            var sensors = await Run("kubectl", ["get", "daemonsets", "-A", "-l", "app.kubernetes.io/name=falco", "-o", "name"],
                "Cannot check for another Falco sensor.");
            if (!string.IsNullOrWhiteSpace(sensors)) throw new SafeError("Falco already runs on this cluster. Review sensor ownership first.");
            return;
        }
        // Helm can silently reuse existing CRDs. Reject installations sharing an API group with an existing operator.
        var group = app.Id switch
        {
            "trivy" => ".aquasecurity.github.io",
            "external-secrets" => ".external-secrets.io",
            "kubearmor" => ".security.kubearmor.com",
            "spire" => ".spire.spiffe.io",
            "sigstore" => ".policy.sigstore.dev",
            "velero" => ".velero.io",
            _ => throw new SafeError("Unsupported security chart.")
        };
        var crds = await Run("kubectl", ["get", "crd", "-o", "name"], "Cannot check for existing security definitions.");
        if (crds.Split('\n').Any(name => name.Trim().EndsWith(group, StringComparison.Ordinal)))
            throw new SafeError($"Existing {app.Label} definitions found. Review the current owner before installing.");
        if (app.Id == "spire")
        {
            var driver = await Run("kubectl", ["get", "csidriver/csi.spiffe.io", "--ignore-not-found", "-o", "name"],
                "Cannot verify SPIFFE CSI driver ownership.");
            if (!string.IsNullOrWhiteSpace(driver)) throw new SafeError("A SPIFFE CSI driver already exists. Check who manages it.");
        }
    }
}
