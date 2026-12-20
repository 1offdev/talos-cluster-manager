using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using Manager;
using Microsoft.Extensions.DependencyInjection;
using YamlDotNet.RepresentationModel;

// Opt-in network check. Exercise the real installer with synthetic settings,
// substituting a local renderer for all writes and never invoking kubectl.
internal static class IntegrationCandidateChecks
{
    internal static async Task CheckRelease(string root, string id)
    {
        var services = new ServiceCollection();
        ImageFactory.Register(services);
        IntegrationAssets.Register(services);
        using var provider = services.BuildServiceProvider();
        using var client = provider.GetRequiredService<IHttpClientFactory>().CreateClient(IntegrationAssets.Client);
        var renderer = new Renderer();
        var app = AddOn.Get(id);
        var job = new Job { Name = "example", Vip = "192.0.2.1", Plan = new("example", "192.0.2.1", new()) };
        await new IntegrationInstaller(renderer, root, app, default).Install(job, new(), client);
        Validate(app, renderer.Manifest, job.Name);
        Console.WriteLine($"PASS {app.Label} {app.Version} download, SHA-256 and controller manifests without cluster access");
    }

    internal static async Task Run(string root, bool pinned = false)
    {
        var token = Environment.GetEnvironmentVariable("COMPATIBILITY_GITHUB_TOKEN");
        Environment.SetEnvironmentVariable("COMPATIBILITY_GITHUB_TOKEN", null);
        using var metadata = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            BaseAddress = new Uri("https://api.github.com/"),
            MaxResponseContentBufferSize = 8 * 1024 * 1024
        };
        metadata.DefaultRequestHeaders.UserAgent.ParseAdd("Talos-Manager-Compatibility");
        if (!string.IsNullOrEmpty(token)) metadata.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        using var assets = new HttpClient(IntegrationAssets.CreateHandler());
        assets.DefaultRequestHeaders.UserAgent.ParseAdd("Talos-Manager-Compatibility");
        var results = new List<string> { pinned ? "### Pinned integration checks" : "### Upstream integration checks",
            "Artifact and rendered workload checks only. No live cluster installation.", "", "| Integration | Catalog | Tested | Result |", "|---|---|---|---|" };
        var failures = 0;
        foreach (var source in ReleaseSource.Integrations)
        {
            var app = AddOn.Get(source.Id);
            var version = "Unknown";
            var stage = "release metadata";
            string result;
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                var ct = timeout.Token;
                var candidate = app;
                version = app.Version;
                if (!pinned)
                {
                    version = "Unknown";
                    using var releases = JsonDocument.Parse(await metadata.GetByteArrayAsync(source.Path, ct));
                    version = source.Select(releases.RootElement)?.Version ?? throw new SafeError("No stable match.");
                    if (Version.Parse(version) < Version.Parse(app.Version)) throw new SafeError("Feed is behind the catalog version.");
                    stage = "artifact verification";
                    candidate = Candidate(source, app, releases.RootElement, version);
                }
                var dir = Directory.CreateDirectory(Path.Combine(root, app.Id)).FullName;
                var job = new Job
                {
                    Name = "example",
                    Vip = "192.0.2.1",
                    Nodes = [new("cp1", true)],
                    Plan = new("example", "192.0.2.1", new(), GatewayVip: "192.0.2.2", F5Vip: "192.0.2.3")
                };
                var options = new IntegrationOptions("example", "synthetic", app.Id == "f5" ? "https://lb.example.invalid" : "vc.example.invalid",
                    "Example", string.Join(':', Enumerable.Repeat("A0", 20)));
                stage = "installer and render";
                var renderer = new Renderer();
                await new IntegrationInstaller(renderer, dir, candidate, ct).Install(job, options, assets);
                stage = "workload and API checks";
                Validate(candidate, renderer.Manifest, job.Name);
                result = "Passed";
            }
            catch (Exception e)
            {
                failures++;
                result = $"Failed at {stage}";
                // Never print rendered resources, credentials or raw HTTP responses.
                Console.Error.WriteLine($"{source.Id}: {result} ({e.GetType().Name})" +
                    (e is SafeError ? " " + e.Message : ""));
            }
            var row = $"| {app.Label} | {app.Version} | {version} | {result} |";
            Console.WriteLine(row);
            results.Add(row);
        }
        if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { } summary)
            await File.AppendAllLinesAsync(summary, results);
        if (failures != 0) throw new Exception($"{failures} integration checks failed or were blocked.");
    }

    private static AddOn Candidate(ReleaseSource source, AddOn app, JsonElement releases, string version)
    {
        if (version == app.Version) return app;
        // Keep the approved host, repository and asset naming convention. Source archives
        // and files without an official release digest need independent maintainer review.
        var url = app.Url.Replace(app.Version, version, StringComparison.Ordinal);
        if (!url.StartsWith($"https://github.com/{source.Project}/releases/download/", StringComparison.Ordinal))
            throw new SafeError("New upstream version requires a reviewed digest.");
        var release = releases.EnumerateArray().Single(r => r.GetProperty("tag_name").GetString() == source.Prefix + version);
        var asset = release.GetProperty("assets").EnumerateArray().SingleOrDefault(a => a.GetProperty("browser_download_url").GetString() == url);
        if (asset.ValueKind != JsonValueKind.Object || !asset.TryGetProperty("digest", out var hash) ||
            hash.GetString() is not { } value || !Regex.IsMatch(value, @"\Asha256:[a-f0-9]{64}\z"))
            throw new SafeError("Expected release asset or SHA-256 missing.");
        return app with { Version = version, Url = url, Sha256 = value[7..] };
    }

    private sealed class Renderer : ITools
    {
        public string Manifest { get; private set; } = "";

        public async Task<Result> Run(string tool, string[] args, CancellationToken ct, Dictionary<string, string>? env = null,
            string? cwd = null, int seconds = 120, string? input = null)
        {
            if (tool == "helm" && args is ["install", var release, var path, "--namespace", var ns, "--values", "-", ..])
            {
                var rendered = await new Tools().Run("helm", ["template", release, path, "--namespace", ns, "--values", "-",
                    "--kube-version", TalosEngine.Kubernetes, "--include-crds"], ct, env, cwd, 60, input);
                if (rendered.Code != 0) throw new SafeError("Helm could not render the installer values.");
                Manifest = rendered.Output;
                return new(0, "", "");
            }
            if (tool != "kubectl") throw new SafeError("Unknown integration tool.");
            if (args is ["create", "-f", var file, ..] && file != "-") Manifest = await File.ReadAllTextAsync(file, ct);
            var version = TalosEngine.Kubernetes.Split('.');
            return new(0, args[1] switch
            {
                "--raw=/version" => JsonSerializer.Serialize(new { major = version[0], minor = version[1] }),
                "can-i" => "yes",
                "storageclass" => "true",
                "nodes" => "vsphere://synthetic",
                _ => ""
            }, "");
        }
    }

    internal static void Validate(AddOn app, string manifest, string cluster)
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(manifest));
        var required = IntegrationProbe.Targets(app.Id, cluster).ToHashSet(StringComparer.Ordinal);
        foreach (var document in yaml.Documents)
        {
            // Chart separators and comments can produce empty YAML documents.
            if (document.RootNode is YamlScalarNode { Value: "" or null }) continue;
            CheckResource(document.RootNode, 0);
        }
        if (required.Count > 0) throw new SafeError("Missing expected resources: " + string.Join(", ", required));

        void CheckResource(YamlNode node, int depth)
        {
            if (depth > 8 || node is not YamlMappingNode resource)
                throw new SafeError("Invalid Kubernetes resource.");
            var kind = resource["kind"].ToString();
            if (kind == "List")
            {
                foreach (var item in (YamlSequenceNode)resource["items"]) CheckResource(item, depth + 1);
                return;
            }
            var metadata = (YamlMappingNode)resource["metadata"];
            var name = metadata["name"].ToString();
            if (metadata.Children.TryGetValue("namespace", out var ns) && ns.ToString() != app.Namespace) return;
            var group = resource["apiVersion"].ToString().Split('/')[0];
            var type = kind.ToLowerInvariant();
            if (kind == "Prometheus") type += "." + group;
            if (required.Remove(type + "/" + name) && kind is "Deployment" or "StatefulSet" or "DaemonSet" &&
                resource["apiVersion"].ToString() != "apps/v1")
                throw new SafeError("Unexpected workload API version.");
            if (app.Id is "metrics" or "argo" && kind == "Service" &&
                ((YamlMappingNode)resource["spec"]).Children.TryGetValue("type", out var service) &&
                service.ToString() is "LoadBalancer" or "NodePort")
                throw new SafeError("Chart would expose a service outside the cluster.");
        }
    }

    internal static void Regression()
    {
        var app = AddOn.Get("cpi");
        const string manifest = """
            ---
            # empty document
            ---
            apiVersion: v1
            kind: List
            items:
              - apiVersion: apps/v1
                kind: DaemonSet
                metadata: { name: vsphere-cpi, namespace: kube-system }
            """;
        Validate(app, manifest, "example");
        foreach (var broken in new[] { manifest.Replace("vsphere-cpi", "renamed"),
            manifest.Replace("apps/v1", "extensions/v1beta1"), manifest.Replace("kube-system", "other") })
        {
            try { Validate(app, broken, "example"); }
            catch (SafeError) { continue; }
            throw new Exception("Incompatible workload accepted.");
        }
        Console.WriteLine("PASS integration manifest list, workload rename, namespace and API drift");
    }
}
