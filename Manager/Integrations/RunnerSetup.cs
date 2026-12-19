using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Manager;

public record RunnerOptions(string Url, string Secret, int Min, int Max, string Token = "")
{
    public override string ToString() => "Runner settings (redacted)";
}

internal static class RunnerSetup
{
    internal const string Namespace = "arc-runners";
    internal const string Release = "talos-arc-runners";
    internal const string Chart = "gha-runner-scale-set";
    internal const string Credential = "github-config";
    // Multi-architecture OCI index, linux/amd64 and linux/arm64.
    internal const string Image = "ghcr.io/actions/actions-runner:2.339.1@sha256:c42d2486c3e48af611257202bf1616cceaa916d5b56d5a1c84a5a138d206e84f";
    internal static string Name(string cluster) => cluster + "-runners";
    internal static string Target(string cluster) => "autoscalingrunnersets.actions.github.com/" + Name(cluster);

    internal static void Validate([NotNull] RunnerOptions? options)
    {
        if (options == null || options.Url.Length > 512 || !Uri.TryCreate(options.Url, UriKind.Absolute, out var url) ||
            url.Scheme != "https" || !url.IsDefaultPort || url.UserInfo != "" || url.Fragment != "" || url.Query != "" ||
            url.IsLoopback || url.HostNameType != UriHostNameType.Dns || !url.Host.Contains('.') ||
            !Regex.IsMatch(url.Host, @"\A[a-z0-9.-]+[a-z0-9]\z") || url.AbsoluteUri != options.Url ||
            !Regex.IsMatch(url.AbsolutePath, @"\A/[A-Za-z0-9][A-Za-z0-9-]{0,38}(?:/[A-Za-z0-9._-]{1,100})?\z") ||
            url.AbsolutePath.StartsWith("/enterprises/", StringComparison.OrdinalIgnoreCase) ||
            url.AbsolutePath.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            throw new SafeError("Use the exact HTTPS organization or repository URL on GitHub or GHES. Omit .git, trailing slash and credentials.");
        if (options.Min < 0 || options.Max is < 1 or > 20 || options.Min > options.Max)
            throw new SafeError("Set a maximum of 1–20 runners and a minimum between zero and that maximum.");
        if (!Regex.IsMatch(options.Secret, @"\A[a-z](?:[a-z0-9-]{0,61}[a-z0-9])?\z") ||
            options.Secret is "true" or "false" or "null" or "no" or "yes" or "on" or "off")
            throw new SafeError("Use a Secret name starting with a lowercase letter, with only lowercase letters, digits and internal hyphens.");
        if (options.Token.Length != 0 && (options.Secret != Credential || options.Token.Length > 1024 ||
            options.Token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('_' or '-'))))
            throw new SafeError("Check the GitHub token format and use the generated Secret name.");
    }

    internal static object Values(RunnerOptions options, string cluster)
    {
        Validate(options);
        if (!Regex.IsMatch(cluster, @"\A[a-z][a-z0-9-]{1,30}[a-z0-9]\z"))
            throw new SafeError("Check the cluster name for runner registration.");
        return new
        {
            githubConfigUrl = options.Url,
            githubConfigSecret = options.Secret,
            minRunners = options.Min,
            maxRunners = options.Max,
            runnerScaleSetName = Name(cluster),
            controllerServiceAccount = new { name = "talos-arc-gha-rs-controller", @namespace = "arc-systems" },
            template = new
            {
                spec = new
                {
                    automountServiceAccountToken = false,
                    securityContext = new { runAsNonRoot = true, runAsUser = 1001, seccompProfile = new { type = "RuntimeDefault" } },
                    containers = new[]
                    {
                        new
                        {
                            name = "runner", image = Image, command = new[] { "./run.sh" },
                            securityContext = new { allowPrivilegeEscalation = false, capabilities = new { drop = new[] { "ALL" } } },
                            resources = new { requests = new { cpu = "500m", memory = "1Gi" }, limits = new { cpu = "2", memory = "4Gi" } }
                        }
                    }
                }
            }
        };
    }
}

internal sealed partial class IntegrationInstaller
{
    internal async Task InstallRunners(Job job, RunnerOptions? options, Func<Task<string>> download)
    {
        RunnerSetup.Validate(options);
        var values = RunnerSetup.Values(options, job.Name);
        var controller = AddOn.Get("arc");
        if (app.Version != controller.Version ||
            (await IntegrationProbe.Read(tools, dir, job.Plan, controller, ct)).State != "Healthy")
            throw new SafeError("Check readiness and version of the Actions Runner Controller first.");
        var identity = await Run("kubectl", ["get", "deployment/talos-arc-gha-rs-controller", "-n", controller.Namespace,
            "-o", @"jsonpath={.metadata.labels.app\.kubernetes\.io/version}/{.spec.template.spec.serviceAccountName}"],
            "Cannot confirm the controller version and service account.");
        if (identity.Trim() != controller.Version + "/talos-arc-gha-rs-controller")
            throw new SafeError("Check that the installed ARC controller version and service account match this scale set.");
        var ns = RunnerSetup.Namespace;
        var existing = await Run("kubectl", ["get", "namespace", ns, "--ignore-not-found", "-o", "name"],
            "Unable to inspect the runner namespace.");
        var sets = await Run("kubectl", ["get", "autoscalingrunnersets.actions.github.com", "--all-namespaces",
            "-l", "actions.github.com/scale-set-name=" + RunnerSetup.Name(job.Name), "-o", "name"],
            "Check access to ARC scale sets and the installed CRDs.");
        if (!string.IsNullOrWhiteSpace(sets)) throw new SafeError("A scale set with this name exists. Inspect its owner and GitHub registration.");
        if (options.Token == "")
        {
            if (string.IsNullOrWhiteSpace(existing)) throw new SafeError("Prepare the dedicated arc-runners namespace and referenced Secret first.");
            var workloads = await Run("kubectl", ["get", "pods,deployments,statefulsets,daemonsets,jobs,cronjobs,autoscalingrunnersets.actions.github.com",
                "-n", ns, "-o", "name"], "Cannot inspect the dedicated runner namespace.");
            if (!string.IsNullOrWhiteSpace(workloads)) throw new SafeError("Use a dedicated arc-runners namespace without existing workloads.");
            const string keys = "go-template={{if or .data.github_token (and .data.github_app_id .data.github_app_installation_id .data.github_app_private_key)}}ok{{end}}";
            var result = await Run("kubectl", ["get", "secret/" + options.Secret, "-n", ns, "-o", keys],
                "Cannot check the GitHub credential Secret.");
            if (result.Trim() != "ok") throw new SafeError("Check the PAT or GitHub App key names in the referenced Secret.");
        }
        else if (!string.IsNullOrWhiteSpace(existing))
            throw new SafeError("The namespace exists. Inspect existing resources and use an existing Secret instead.");
        var chart = await download();
        if (options.Token != "")
        {
            await Create(new { apiVersion = "v1", kind = "Namespace", metadata = new { name = ns } }, "runner namespace");
            await Secret(options.Secret, new { github_token = options.Token });
        }
        await Run("helm", ["install", RunnerSetup.Release, chart, "--namespace", ns, "--values", "-", "--wait=watcher", "--timeout", "5m"],
            "Runner installation not confirmed. Inspect the Helm release and ARC controller.", JsonSerializer.Serialize(values), 320);
        await Run("kubectl", ["wait", RunnerSetup.Target(job.Name), "-n", ns, "--for=jsonpath={.status.phase}=Running", "--timeout=240s"],
            "ARC did not report Running. Verify GitHub access, token scopes, trusted certificates and listener events.", timeout: 250);
        if ((await IntegrationProbe.Read(tools, dir, job.Plan, app, ct)).State != "Healthy")
            throw new SafeError("Scale set status changed. Inspect the current generation and ARC listener.");
    }
}
