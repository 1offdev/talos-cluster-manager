using Manager;
using Microsoft.EntityFrameworkCore;
using System.Text;
using System.Text.Json;
using YamlDotNet.RepresentationModel;

internal static class GitExportChecks
{
    private const string Secret = "synthetic-private-value";
    internal static async Task Run(bool releases = false, string? output = null)
    {
        var job = new Job
        {
            Name = "test", Vip = "192.0.2.2", Kubeconfig = Secret, Status = "Complete",
            Plan = new("test", "192.0.2.2", new(), GatewayVip: "192.0.2.3", F5Vip: "192.0.2.4")
        };
        using var client = new HttpClient(IntegrationAssets.CreateHandler());
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Talos-Manager-Checks");
        var source = new GitSource("https://git.example.org/team/test.git", "main", "clusters/test", "default", "", "", true);
        if (GitOps.Preview(job, AddOn.Get("flux-sync"), source).Contains("targetNamespace") ||
            !GitOps.Preview(job, AddOn.Get("flux-sync"), source with { PreserveNamespaces = false }).Contains("targetNamespace"))
            throw new Exception("Flux tenant namespace override changed.");
        foreach (var app in AddOn.Catalog.Where(a => GitExport.Supports(a.Id)))
        {
            var pinned = app.Url.EndsWith(".yaml", StringComparison.Ordinal);
            if (pinned != releases) continue;
            var body = pinned ? await IntegrationAssets.Fetch(client, app, default) : [];
            foreach (var controller in new[] { "flux", "argo" })
            {
                var (target, scope) = app.Id switch
                {
                    "cpi" => ("vc.example.org", "Example"),
                    "arc-runners" => ("https://github.com/example/project", "github-config"),
                    "listener" => ("app.example.org", "example-tls"),
                    "f5" => ("https://lb.example.org", "Dedicated"),
                    _ => ("", "Example")
                };
                var plan = new ExportPlan(app.Id, controller, source.Directory, target, scope, string.Join(':', Enumerable.Repeat("A0", 20)));
                var file = await GitExport.Build(job, plan, (_, _) => Task.FromResult(body), default);
                if (output != null)
                {
                    var dir = Directory.CreateDirectory(Path.Combine(output, controller));
                    await File.WriteAllTextAsync(Path.Combine(dir.FullName, app.Id + ".yaml"), file.Body);
                }
                if (file.Body.Contains(Secret) || file.Path != "clusters/test/" + app.Id + ".yaml")
                    throw new Exception("Export leaked secrets or changed destination.");
                var stream = new YamlStream();
                stream.Load(new StringReader(file.Body));
                var items = stream.Documents.Select(d => d.RootNode).OfType<YamlMappingNode>().ToArray();
                if (items.Any(i => i["kind"].ToString() == "Secret")) throw new Exception("Secret exported.");
                if (GitExport.Raw(app))
                {
                    var marked = items.Count(i => ((YamlMappingNode)i["metadata"]).Children.TryGetValue("annotations", out var a) &&
                        ((YamlMappingNode)a).Children.TryGetValue("tcm.io/integration-version", out var v) && v.ToString() == app.Version);
                    if (marked != IntegrationProbe.Targets(app.Id, job.Name).Length) throw new Exception("Missing version evidence for " + app.Id);
                }
                else
                {
                    var flux = controller == "flux";
                    var resource = items.Single(i => i["kind"].ToString() == (flux ? "HelmRelease" : "Application"));
                    if (resource["metadata"]["name"].ToString() != "talos-" + app.Id ||
                        !file.Body.Contains(GitExport.Revision(app)) || !file.Body.Contains(GitExport.Source(app.Id).Repo))
                        throw new Exception("Lost GitOps source identity for " + app.Id);
                    if (app.Id == "arc-runners" && (!file.Body.Contains("github-config") || file.Body.Contains("github_token")))
                        throw new Exception("Invalid runner credential reference.");
                }
            }
            if (releases) Console.WriteLine("PASS pinned manifest export " + app.Id);
        }
        if (releases) return;
        var settings = new ExportPlan("trivy", "flux", "clusters/test");
        foreach (var path in new[] { "../escape", "foo/../bar", ".github/workflows", "test?x", "/root" })
        {
            try { GitExport.Validate(job, settings with { Directory = path }); }
            catch (SafeError) { continue; }
            throw new Exception("Unsafe path accepted.");
        }
        var pool = await GitExport.Build(job, new("metallb", "flux", "clusters/test", PoolOnly: true), (_, _) => throw new Exception(), default);
        if (!pool.Body.Contains("192.0.2.3/32") || pool.Body.Contains("HelmRelease") || !pool.Path.EndsWith("metallb-pool.yaml"))
            throw new Exception("VIP configuration was not separated from the initial Helm release.");
        var appUnderReview = AddOn.Get("trivy");
        const string existing = """{"metadata":{"annotations":{"meta.helm.sh/release-name":"talos-trivy","meta.helm.sh/release-namespace":"trivy-system"}}}""";
        PublicationPreflight.Validate(appUnderReview, "flux", true, 1, existing);
        foreach (var conflict in new[] { ("argo", true, existing), ("flux", false, existing),
            ("flux", true, existing.Replace("talos-trivy", "other")), ("flux", true, """{"items":[]}""") })
        {
            try { PublicationPreflight.Validate(appUnderReview, conflict.Item1, conflict.Item2, 1, conflict.Item3); }
            catch (SafeError) { continue; }
            throw new Exception("Competing owner accepted.");
        }
        var reviewed = await GitExport.Build(job, settings, (_, _) => throw new Exception(), default);
        foreach (var host in new[] { "github.com", "git.example.org" })
        {
            var config = new PullRequestTarget($"https://{host}/example/platform.git", "main", Secret);
            var publication = new Publication(settings, reviewed.Digest, config, "tcm/test");
            foreach (var failure in new[] { 0, 1, 2, 3, 4 })
            {
                var handler = new GitHub(failure, host, reviewed);
                using var http = new HttpClient(handler);
                try
                {
                    var result = await publication.Open(http, reviewed, default);
                    if (failure != 0 || result != $"https://{host}/example/platform/pull/42") throw new Exception("Unexpected draft response.");
                }
                catch (SafeError e) when (failure == handler.Calls && failure != 0 && !e.Message.Contains(Secret)) { }
            }
        }
        Console.WriteLine("PASS Flux and Argo exports, namespace preservation, release versions, GitHub and GHES draft failure boundaries");
    }

    internal static async Task Render(string root)
    {
        await Run(output: root);
        await Run(true, root);
        foreach (var controller in new[] { "flux", "argo" })
        {
            var folder = Path.Combine(root, controller);
            var resources = Directory.GetFiles(folder, "*.yaml").Select(path => "- " + Path.GetFileName(path));
            await File.WriteAllTextAsync(Path.Combine(folder, "kustomization.yaml"), "resources:\n" + string.Join("\n", resources));
            var result = await new Tools().Run("kubectl", ["kustomize", "."], default, cwd: folder);
            if (result.Code != 0 || !result.Output.Contains("tcm.io/integration-version") || result.Output.Contains(Secret))
                throw new Exception($"Could not render {controller} exports with kubectl kustomize.");
            Console.WriteLine($"PASS {controller} directory renders with kubectl kustomize");
        }
    }

    internal static async Task Queue(ConsoleService service, Store db, Job job, Vault vault, IDbContextFactory<Store> factory)
    {
        await IntegrationWorker.Initialize(db);
        job = await db.Jobs.SingleAsync(j => j.Id == job.Id);
        job.Status = "Complete";
        job.Kubeconfig = vault.Seal($"kubeconfig-{job.Id}", Secret);
        await db.SaveChangesAsync();
        var plan = new ExportPlan("trivy", "flux", "clusters/test");
        var target = new PullRequestTarget("https://github.com/example/platform.git", "main", Secret);
        var file = await GitExport.Build(job, plan, (_, _) => throw new Exception(), default);
        Task Submit(string? prior, string name) => service.SubmitExport(job.Id, plan, file.Digest, target, name, prior);
        async Task Reject(string name)
        {
            try { await Submit(null, name); }
            catch (SafeError) { return; }
            throw new Exception("Publication guard bypassed.");
        }
        await Reject("wrong-confirmation");
        await Submit(null, job.Name);
        await Reject(job.Name);
        var pending = (await service.Publications(job.Id)).Single();
        var payload = await db.Database.SqlQueryRaw<string>("SELECT Payload AS Value FROM GitPublications").SingleAsync();
        if (payload.Contains(Secret) || pending.State != "Queued") throw new Exception("Publication not protected.");
        await db.Database.ExecuteSqlRawAsync("UPDATE GitPublications SET State='Running'");
        await PublicationWorker.Pause(db, false);
        await Reject(job.Name);
        await Submit(pending.Head, job.Name);
        var handler = new GitHub(0, "github.com", file);
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var worker = new PublicationWorker(factory, vault, null!, new Clients(handler), new Probes(),
                new Scratch(dir.FullName), Microsoft.Extensions.Logging.Abstractions.NullLogger<PublicationWorker>.Instance);
            await worker.RunOne(default);
            await worker.RunOne(default);
            var finished = (await service.Publications(job.Id)).Single();
            if (handler.Calls != 4 || finished.State != "Submitted" || finished.Link != "https://github.com/example/platform/pull/42")
                throw new Exception("Draft was not confirmed or was replayed.");
            await Submit(finished.Head, job.Name);
            await PublicationWorker.Pause(db, true);
            if ((await service.Publications(job.Id)).Single().State != "Paused" ||
                await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM GitPublications WHERE Payload IS NOT NULL").SingleAsync() != 0)
                throw new Exception("Restored request could be replayed or left credentials behind.");
        }
        finally { dir.Delete(true); }
        Console.WriteLine("PASS protected draft queue, duplicate guard, restored and interrupted pause, single submission and token removal");
    }

    private sealed class Clients(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, false);
    }

    private sealed class Probes : ITools
    {
        public Task<Result> Run(string tool, string[] args, CancellationToken ct, Dictionary<string, string>? env = null,
            string? cwd = null, int seconds = 120, string? input = null)
        {
            if (tool != "kubectl" || args[0] != "get" || !args.Contains("deployment/talos-trivy-trivy-operator"))
                throw new Exception("Unexpected preflight operation.");
            return Task.FromResult(new Result(0, """{"items":[]}""", ""));
        }
    }

    private sealed class GitHub(int failAt, string host, GitFile file) : HttpMessageHandler
    {
        public int Calls;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var prefix = host == "github.com" ? "https://api.github.com" : "https://" + host + "/api/v3";
            var route = ++Calls switch
            {
                1 => "GET git/ref/heads/main", 2 => "POST git/refs",
                3 => "PUT contents/" + file.Path, 4 => "POST pulls", _ => throw new Exception("Unexpected retry.")
            };
            if (request.Method.Method + " " + request.RequestUri!.AbsoluteUri.Replace(prefix + "/repos/example/platform/", "") != route ||
                request.Headers.Authorization?.Parameter != Secret) throw new Exception("Unexpected authority or action.");
            var body = request.Content == null ? "{}" : await request.Content.ReadAsStringAsync(ct);
            using var json = JsonDocument.Parse(body);
            if (body.Contains(Secret) || Calls == 4 && !json.RootElement.GetProperty("draft").GetBoolean() ||
                Calls == 3 && (json.RootElement.TryGetProperty("sha", out _) ||
                    Encoding.UTF8.GetString(json.RootElement.GetProperty("content").GetBytesFromBase64()) != file.Body))
                throw new Exception("Unexpected publication data.");
            return new(Calls == failAt ? System.Net.HttpStatusCode.Forbidden : System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(Calls == failAt ? Secret : """{"object":{"sha":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"},"number":42}""")
            };
        }
    }
}
