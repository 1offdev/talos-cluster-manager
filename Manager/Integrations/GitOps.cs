using System.Text.Json;
using System.Text.RegularExpressions;

namespace Manager;

public sealed record GitSource(string Url, string Branch, string Directory, string Namespace, string Username, string Token, bool PreserveNamespaces = false)
{
    public override string ToString() => "Git source (redacted)";
}

internal static class GitOps
{
    internal static void Validate(Job job, AddOn app, GitSource? source)
    {
        if (app.Id is not ("flux-sync" or "argo-sync") || source == null ||
            job.Status != "Complete" || job.Plan.Imported || (job.Kubeconfig == null && !job.HasKubeconfig))
            throw new SafeError("Choose an installed controller on a managed cluster.");
        if (!Uri.TryCreate(source.Url, UriKind.Absolute, out var url) || url.Scheme != "https" ||
            url.IsLoopback || url.Query != "" || url.Fragment != "" || url.UserInfo != "" || source.Url.Length > 512 ||
            !Regex.IsMatch(url.AbsolutePath, @"\A/[\w./-]+\.git\z") || url.AbsoluteUri != source.Url)
            throw new SafeError("Enter a canonical HTTPS clone URL ending in .git without credentials, query or fragment.");
        if (!Regex.IsMatch(source.Namespace, @"\A[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\z") ||
            source.Directory.Length > 240 || source.Branch.Length > 120 ||
            !Regex.IsMatch(source.Branch, @"\A[A-Za-z0-9][A-Za-z0-9_./-]*\z") ||
            source.Branch.Contains("..") || source.Branch.EndsWith('/') ||
            source.Directory != "." && source.Directory.Split('/').Any(part => !Regex.IsMatch(part, @"\A[\w-][\w.-]*\z")))
            throw new SafeError("Check the branch, existing destination namespace and relative repository path.");
        if ((source.Username == "") != (source.Token == "") || source.Username.Length > 128 || source.Token.Length > 2048 ||
            source.Username.Any(char.IsControl) || source.Token.Any(char.IsControl))
            throw new SafeError("Enter a username and a repository-scoped read token, or leave both empty for public Git.");
    }

    internal static async Task Apply(ITools tools, Dictionary<string, string> environment, string dir,
        Job job, AddOn app, GitSource source, CancellationToken ct)
    {
        Validate(job, app, source);
        var flux = app.Id == "flux-sync";
        var name = job.Name + "-bootstrap";
        var ns = app.Namespace;
        var secret = name + "-git";
        var privateRepo = source.Token != "";
        async Task Run(string[] args, string error, object? input = null)
        {
            var r = await tools.Run("kubectl", args, ct, environment, dir, 285,
                input == null ? null : JsonSerializer.Serialize(input));
            if (r.Code != 0) throw new SafeError(error);
        }
        Task Create(object manifest) => Run(["create", "-f", "-"],
            "Resource creation was not confirmed. Inspect existing GitOps resources and secrets before retrying.", manifest);
        await Run(["get", "namespace", source.Namespace, "-o", "name"], "Destination namespace must already exist.");
        if (privateRepo)
        {
            var labels = new Dictionary<string, string>();
            var data = new Dictionary<string, string> { ["username"] = source.Username, ["password"] = source.Token };
            if (!flux)
            {
                labels["argocd.argoproj.io/secret-type"] = "repository";
                data["type"] = "git";
                data["url"] = source.Url;
            }
            await Create(new { apiVersion = "v1", kind = "Secret", metadata = new { name = secret, @namespace = ns, labels }, stringData = data });
        }
        var resources = Resources(name, app, source, privateRepo);
        await Create(resources[0]);
        if (flux)
        {
            await Run(["wait", "-n", ns, "--for=condition=Ready", "gitrepositories.source.toolkit.fluxcd.io/" + name, "--timeout=240s"],
                "Flux could not confirm the Git source. Check repository access, branch, DNS and TLS.");
            await Create(resources[1]);
            await Run(["wait", "-n", ns, "--for=condition=Ready", "kustomizations.kustomize.toolkit.fluxcd.io/" + name, "--timeout=240s"],
                "Flux has not confirmed reconciliation. Inspect the Kustomization and workload health.");
        }
        else
        {
            await Run(["wait", "-n", ns, "--for=jsonpath={.status.sync.status}=Synced", "applications.argoproj.io/" + name, "--timeout=240s"],
                "Argo CD has not confirmed sync. Inspect the Application and repository credentials.");
        }
    }

    // Only non-secret resources enter the preview, using the same builder as the worker.
    internal static string Preview(Job job, AddOn app, GitSource source)
    {
        Validate(job, app, source);
        var items = Resources(job.Name + "-bootstrap", app, source, source.Token != "");
        return JsonSerializer.Serialize(new { apiVersion = "v1", kind = "List", items }, new JsonSerializerOptions { WriteIndented = true });
    }

    private static object[] Resources(string name, AddOn app, GitSource source, bool privateRepo)
    {
        var metadata = new { name, @namespace = app.Namespace };
        if (app.Id == "flux-sync")
        {
            var secret = name + "-git";
            var spec = new Dictionary<string, object> { ["url"] = source.Url, ["interval"] = "1m", ["ref"] = new { branch = source.Branch } };
            if (privateRepo) spec["secretRef"] = new { name = secret };
            var repository = new { apiVersion = "source.toolkit.fluxcd.io/v1", kind = "GitRepository", metadata, spec };
            var sync = new Dictionary<string, object>
            {
                ["interval"] = "5m",
                ["path"] = source.Directory == "." ? "./" : "./" + source.Directory,
                ["prune"] = false,
                ["wait"] = true,
                ["sourceRef"] = new { kind = "GitRepository", name }
            };
            if (!source.PreserveNamespaces) sync["targetNamespace"] = source.Namespace;
            var kustomization = new
            {
                apiVersion = "kustomize.toolkit.fluxcd.io/v1",
                kind = "Kustomization",
                metadata,
                spec = sync
            };
            return [repository, kustomization];
        }
        else
        {
            var application = new
            {
                apiVersion = "argoproj.io/v1alpha1",
                kind = "Application",
                metadata,
                spec = new
                {
                    project = "default",
                    destination = new { server = "https://kubernetes.default.svc", @namespace = source.Namespace },
                    source = new { repoURL = source.Url, targetRevision = source.Branch, path = source.Directory },
                    syncPolicy = source.PreserveNamespaces
                        ? (object)new { automated = new { prune = false, selfHeal = false }, syncOptions = new[] { "ServerSideApply=true", "FailOnSharedResource=true" } }
                        : new { automated = new { prune = false, selfHeal = false } }
                }
            };
            return [application];
        }
    }
}
