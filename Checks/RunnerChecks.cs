using Manager;
using System.Text.Json;

internal static class RunnerChecks
{
    private const string Sensitive = "synthetic-sensitive-value";
    private const string Running = """
        {"kind":"AutoscalingRunnerSet","metadata":{"name":"example-runners","generation":2},
         "status":{"phase":"Running","observedGeneration":2,"message":"synthetic-sensitive-value"}}
        """;

    internal static async Task Run(string root)
    {
        var job = new Job { Name = "example", Vip = "192.0.2.1", Plan = new("example", "192.0.2.1", new()) };
        var app = AddOn.Get("arc-runners");
        if (app.Dependencies is not ["arc"] || app.Version != AddOn.Get("arc").Version)
            throw new Exception("ARC charts are out of sync.");
        var options = new RunnerOptions("https://github.example.org/team/project", RunnerSetup.Credential, 0, 2, Sensitive);
        RunnerSetup.Validate(options with { Url = "https://github.com/owner/repository" });
        RunnerSetup.Validate(options with { Url = "https://github.com/organization" });
        foreach (var item in new[] { options with { Url = "http://github.example.org/team" },
            options with { Url = "https://github.example.org/org/name.git" },
            options with { Url = "https://github.example.org/team?token=bogus" },
            options with { Url = "https://localhost/org" }, options with { Url = "https://github.com/enterprises/team" },
            options with { Url = "https://github.com/team/project/actions" },
            options with { Secret = "other" }, options with { Token = "", Secret = "bad\nname" },
            options with { Min = -1 }, options with { Min = 3 }, options with { Max = 21 } })
        {
            try { RunnerSetup.Validate(item); }
            catch (SafeError) { continue; }
            throw new Exception("Runner settings accepted an unsafe value.");
        }
        var values = JsonSerializer.Serialize(RunnerSetup.Values(options, job.Name));
        if (values.Contains(Sensitive) || options.ToString().Contains(Sensitive) || values.Contains("dind") ||
            !values.Contains("\"automountServiceAccountToken\":false") || !values.Contains("\"allowPrivilegeEscalation\":false"))
            throw new Exception("Runner pod or credential isolation failed.");
        foreach (var scenario in new[] { "create", "reference", "conflict", "missing", "collision", "mismatch", "pending" })
        {
            var tools = new Capture(scenario);
            var requested = scenario is "reference" or "missing" ? options with { Token = "" } : options;
            var installer = new IntegrationInstaller(tools, root, app, default);
            try
            {
                await installer.InstallRunners(job, requested, () => Task.FromResult("chart"));
                if (scenario is not ("create" or "reference") || tools.HelmValues != values ||
                    tools.Creates != (scenario == "create" ? 2 : 0) || !tools.Waited)
                    throw new Exception("Unexpected runner installation result.");
            }
            catch (SafeError e)
            {
                if (scenario is "create" or "reference" || e.Message.Contains(Sensitive) ||
                    (scenario == "pending" ? !tools.Waited : tools.HelmValues != null || tools.Creates != 0))
                    throw new Exception("Unexpected runner recovery result.", e);
            }
        }
        var stale = IntegrationProbe.Parse(app.Id, job.Plan, Running.Replace("observedGeneration\":2", "observedGeneration\":1"));
        if (!stale.NeedsAttention || stale.Detail.Contains(Sensitive)) throw new Exception("Trusted outdated runner state.");
        Console.WriteLine("PASS runner limits, GitHub destinations, credential isolation, conflict handling and generation-aware status");
    }

    private sealed class Capture(string scenario) : ITools
    {
        internal int Creates;
        internal bool Waited;
        internal string? HelmValues;
        public Task<Result> Run(string tool, string[] args, CancellationToken ct, Dictionary<string, string>? env = null,
            string? cwd = null, int seconds = 120, string? input = null)
        {
            if (args.Any(a => a.Contains(Sensitive)) || env!.Values.Any(v => v.Contains(Sensitive)))
                throw new Exception("Token entered process metadata.");
            if (tool == "helm") HelmValues = input;
            if (args[0] == "wait") Waited = args.Contains("--for=jsonpath={.status.phase}=Running");
            if (args[0] == "create")
            {
                using var doc = JsonDocument.Parse(input!);
                if (++Creates == 1 && doc.RootElement.GetProperty("kind").GetString() != "Namespace" ||
                    Creates == 2 && doc.RootElement.GetProperty("stringData").GetProperty("github_token").GetString() != Sensitive)
                    throw new Exception("Wrong runner Secret transfer.");
            }
            var output = args[1] switch
            {
                "deployment/talos-arc-gha-rs-controller" when args[^1].StartsWith("jsonpath=") =>
                    scenario == "mismatch" ? "unknown" : AddOn.Get("arc").Version + "/talos-arc-gha-rs-controller",
                "deployment/talos-arc-gha-rs-controller" => """
                    {"kind":"Deployment","metadata":{"name":"talos-arc-gha-rs-controller","generation":1},
                     "spec":{"replicas":1},"status":{"observedGeneration":1,"readyReplicas":1,"updatedReplicas":1}}
                    """,
                "namespace" when scenario is "reference" or "missing" or "conflict" => "namespace/arc-runners",
                "autoscalingrunnersets.actions.github.com" when scenario == "collision" => "existing",
                "secret/github-config" when scenario == "reference" => "ok",
                "autoscalingrunnersets.actions.github.com/example-runners" when args[0] == "get" =>
                    scenario == "pending" ? Running.Replace("Running", "Pending") : Running,
                _ => ""
            };
            return Task.FromResult(new Result(0, output, Sensitive));
        }
    }
}
