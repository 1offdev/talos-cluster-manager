using System.Diagnostics;
using Manager;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

internal static class AssistantChecks
{
    // These phrases informed the vocabulary and ranking. This is a diagnostic,
    // not an independent evaluation or a target for release approval.
    internal static void ReportDevelopmentCoverage()
    {
        var topics = Knowledge.Topics;
        int matched = 0, suggested = 0, total = 0;
        for (int fold = 0; fold < topics.Max(t => t.Examples.Length); fold++)
        {
            var holdout = new HelpEngine(References.All.Select(t => t with
            {
                Examples = t.Examples.Where((_, i) => i != fold).ToArray()
            }).ToArray());
            foreach (var topic in topics.Where(t => t.Examples.Length > fold))
            {
                var result = holdout.Ask(topic.Examples[fold]);
                total++;
                if (result.Topic?.Id == topic.Id) matched++;
                else if (result.Related.Any(t => t.Id == topic.Id)) suggested++;
            }
        }
        Console.WriteLine($"Development cross-validation (ranker only): {matched} direct, {suggested} related, {total - matched - suggested} missed, {total} total");
    }

    internal static async Task GraniteChecks(string root)
    {
        var facts = Granite.Facts(HelpContext.Topic("cordon")!);
        if (Granite.Extract("Invented instructions", facts) != null ||
            Granite.Candidates("cordon a node", facts).Contains(facts[^1]) ||
            Granite.Extract($"Invented instructions {facts[0]}", facts) is not [var selected] || selected != facts[0])
            throw new Exception("Generated text reached a guide highlight");

        await using var services = new ServiceCollection()
            .AddDbContextFactory<Store>(o => o.UseSqlite("Data Source=:memory:")).BuildServiceProvider();
        var model = new Granite(root, new Sessions("unused"), services.GetRequiredService<IDbContextFactory<Store>>(), default);
        if (!model.Available) return;
        var directory = Directory.CreateDirectory(Path.Combine(root, "assistant")).FullName;
        File.WriteAllText(Path.Combine(directory, "enabled"), "test");
        if (model.Enabled || !model.NeedsUpdate) throw new Exception("Stale inference runtime was enabled");
        File.WriteAllText(Path.Combine(directory, "enabled"), Granite.Build);
        await model.Configure(new System.Security.Claims.ClaimsPrincipal(), false);
        if (!model.Enabled) throw new Exception("Anonymous user changed local inference");
        var dialog = new Conversation();
        var page = new HelpContext();
        await dialog.AskAsync("token: private", page, null, model);
        if (dialog.Read().History.Length != 0) throw new Exception("Sensitive question entered inference");
        await dialog.AskAsync("What does cordon mean?", page, null, model);
        var state = dialog.Read();
        if (state.Thinking || state.History.Single().Reply is not { Topic.Id: "cordon", Highlights: null, LocalStatus: not null })
            throw new Exception("Missing model artifacts did not fall back to reviewed text");
        Directory.Delete(directory, true);
        Console.WriteLine("PASS Granite access, prompt rejection, grounded excerpts and missing runtime fallback");
    }

    private static void CheckSelection()
    {
        var page = new HelpContext();
        page.Set("create");
        var chat = new Conversation();
        chat.Draft("unfinished");
        const string standard = "3,2,2,4,4,8,50,0,0,0,0,0,0,0,0";
        var ram = new ElementHelp("input", null, null, FieldGuide.WorkerRAM.Id, "8", standard, false, true, false, false, 4, 256);
        if (!chat.Explain(ram, page) || chat.Read().Draft != "unfinished" ||
            chat.Read().History.Single().Reply.Note?.Contains("28 GiB RAM") != true)
            throw new Exception("Quick explanation lost the draft or plan");
        if (!chat.Explain(ram, page, "Change to 12 GiB?") || chat.Read().Draft != "" ||
            chat.Read().History.Last().Reply.Note?.Contains("36 GiB RAM") != true)
            throw new Exception("Incorrect projected capacity");
        var setting = ram with { Context = null, Topic = null, Label = "Limit" };
        if (setting.Explain(page, "Set this to 300?").Note?.Contains("outside the allowed range") != true ||
            (setting with { Value = "" }).Explain(page, "").Note?.Contains("No value is set") != true)
            throw new Exception("A setting lost its range or empty state");
        foreach (var restricted in new[] { "https://example.invalid", "token: canary", "bearer canary", new string('a', 48) })
            if ((setting with { Value = restricted }).Explain(page, "").Note?.Contains(restricted) != false)
                throw new Exception("Unsafe value passed through a reviewed setting");
        var ambiguous = ram with { Topic = null, Value = null };
        var clarification = ambiguous.Explain(page, "What happens if I increase this to 12 GiB?");
        if (clarification.Topic != null || clarification.Note?.Contains("Select Worker RAM") != true)
            throw new Exception("A size change must not become a worker count");
        if (SelectionContext.Network("invalid-address", "private-value").Contains("private-value") ||
            !SelectionContext.Network(null, null).Contains("IP not recorded") ||
            SelectionContext.Address("192.0.2.5/path") != "not recorded")
            throw new Exception("Network detail was not validated");
        var secret = ram with { Private = true, Value = "sensitive", Context = "not a plan", Topic = FieldGuide.Password.Id };
        if (secret.Explain(page, "").Note?.Contains("sensitive") != false ||
            chat.Explain(secret, page, "password=example") || SelectionContext.Explain(standard + ",1", "", FieldGuide.WorkerRAM) != null)
            throw new Exception("Unsafe selection data accepted");
        if (SelectionContext.Explain(standard, "Change to 4", HelpContext.Topic("workers"))?.Contains("44 GiB RAM") != true ||
            SelectionContext.Explain(standard, "What about quorum?", HelpContext.Topic("controls"))?.Contains("two reachable") != true ||
            SelectionContext.Explain("logs,4,5", "", null)?.Contains("20 MiB") != true)
            throw new Exception("Configuration context mismatch");
    }

    internal static void Run()
    {
        CheckSelection();
        var topics = Knowledge.Topics;
        var timer = Stopwatch.StartNew();
        var engine = HelpEngine.Shared;
        var training = timer.Elapsed.TotalMilliseconds;
        if (topics.Select(t => t.Id).Distinct().Count() != topics.Length ||
            topics.Any(t => t.Examples.Length < 4 || t.Source.Length < 3 || t.Answer.Length < 25))
            throw new Exception("Missing assistant training or guide data");
        if (References.All.Select(t => t.Id).Distinct().Count() != References.All.Length ||
            AddOn.Catalog.Any(a => !References.All.Any(t => t.Id == "addon:" + a.Id && t.Answer.Contains(a.Impact))))
            throw new Exception("Incomplete or duplicate reference content");
        Dictionary<string, string> cases = new()
        {
            ["Where can I add two more worker nodes?"] = "workers",
            ["We need to expand the cluster"] = "workers",
            ["I need more nodes"] = "workers",
            ["why is DRS greyed out"] = "drs",
            ["Which resource pool do I pick?"] = "pool",
            ["Can I use dhcp for the nodes?"] = "dhcp",
            ["How can I register another passkye?"] = "passkeys",
            ["My vCenter certificate failed verification"] = "tls",
            ["How can I configure Keycloak SSO?"] = "sso",
            ["I want a backup of the manager database"] = "backup",
            ["Where do I download the kubeconfig file?"] = "downloads",
            ["What does cordon mean?"] = "cordon",
            ["How can I install Flux?"] = "gitops",
            ["Can we rename the cluster?"] = "rename",
            ["How can we upgrade Talos?"] = "upgrade",
            ["How do I upgrade Kubernetes?"] = "kubernetes",
            ["How to find out who performed a change"] = "audit",
            ["What does VIP stand for?"] = "vip",
            ["What is a virtual IP address?"] = "vip",
            ["How do we reserve a vip?"] = "vip",
            ["How do we remove the entire cluster?"] = "teardown",
            ["what is MetalLB for?"] = "addon:metallb",
            ["what does kyverno install"] = "addon:kyverno",
            ["How does Velero work?"] = "addon:velero",
            ["what is the worker ram setting?"] = "field:Worker RAM (GiB)",
            ["What does cooldown mean?"] = "field:Cooldown (minutes)",
            ["Can you explain node labels?"] = "field:Node labels",
            ["what does the crowdstrike operator do?"] = "addon:falcon",
            ["Can I run my own github runners?"] = "runners"
        };
        var failures = new List<string>();
        timer.Restart();
        foreach (var (question, id) in cases.Concat(topics.Select(t => new KeyValuePair<string,string>(t.Title, t.Id))))
        {
            var reply = engine.Ask(question);
            if (reply.Topic?.Id != id) failures.Add($"{question} => {reply.Topic?.Id ?? "unknown"} instead of {id}");
        }
        var duration = timer.Elapsed.TotalMilliseconds;
        if (failures.Count != 0) throw new Exception(string.Join(Environment.NewLine, failures));
        foreach (var unknown in new[] { "", "zxqplkk", "write a poem about bananas", "what is the weather tomorrow", new string('x', 321) })
            if (engine.Ask(unknown).Topic != null) throw new Exception("Unrelated query matched");
        var page = new HelpContext();
        var dialog = new Conversation();
        HelpReply Ask(string text)
        {
            dialog.Ask(text, page);
            return dialog.Read().History.Last().Reply;
        }
        foreach (var greeting in new[] { "how goes it?", "Hi there!", "Hey, how’s it going?", "Good morning!" })
            if (Ask(greeting) is not { Topic: null, Note: not null, Uncertain: false })
                throw new Exception("Greeting misrouted to the guide");
        if (Ask("Hey, how do I create my first cluster?").Topic?.Id != "create" ||
            Ask("who are you?") is not { Topic: null, Note: string identity } || !identity.Contains("Ask TCM") ||
            Ask("where do I find it?").Topic?.Id != "create" ||
            Ask("Who changed something?").Topic?.Id != "audit")
            throw new Exception("Introduction, mixed intent or previous topic lost");
        foreach (var question in new[] { "what is this app's name?", "What does TCM stand for?", "What's this application called?" })
            if (Ask(question).Note?.Contains("Talos Cluster Manager") != true)
                throw new Exception("Product question mistaken for a cluster question");
        if (Ask("what model are you?").Note?.Contains("Granite is off") != true ||
            page.Answer("Which language model powers you?", null, true).Note?.Contains(Granite.ModelName) != true ||
            Ask("How can I rename a cluster?").Topic?.Id != "rename")
            throw new Exception("Assistant identity or runtime status mismatch");
        dialog.Clear();
        page.Set("create");
        Ask("What model are you?");
        var unrelated = new[] { "Do you know Python code?", "I mean how to print number 1 to 10 to the console using Python.",
            "How can I print a calendar in JavaScript?", "Create a poem about flamingos", "Create a Python script", "Write a short story about a server", "What is the weather like today?" };
        foreach (var question in unrelated)
            if (Ask(question) != HelpReply.OutsideGuide || page.Answer(question, null, true) != HelpReply.OutsideGuide)
                throw new Exception($"Unrelated question received a suggestion: {question}");
        var originalIds = dialog.Read().History.Select(t => t.Id).ToArray();
        if (Ask("what questions have I asked so far?").Questions?.SequenceEqual(originalIds) != true ||
            Ask("What was my last question?").Questions?.Single() != originalIds[^1] ||
            Ask("What did I ask about Python?").Questions?.Length != 3 ||
            Ask("How can I add a worker for my Python application?").Topic?.Id != "workers")
            throw new Exception("Missing session recall or relevant task lost");
        Ask("How can I install Kyverno?");
        Ask("Show my chat history");
        if (Ask("Which version is it?").Topic?.Answer.Contains(AddOn.Get("kyverno").Version) != true)
            throw new Exception("Recap displaced the previous guide topic");
        dialog.Clear();
        if (Ask("what did we discuss?").Questions is not []) throw new Exception("Cleared questions recalled");
        var create = HelpContext.Topic("create")!;
        if (HelpDestination.For(create, true, false, true)?.Url != "/?view=Create" ||
            HelpDestination.For(create, true, false, false)?.View != "Connection" ||
            HelpDestination.For(create, false, true, true) != null ||
            HelpDestination.For(HelpContext.Topic("users")!, false, false, true) != null ||
            HelpDestination.For(HelpContext.Topic("terminal")!, false, false, true) != null ||
            HelpDestination.For(HelpContext.Topic("passkeys")!, false, false, false)?.Url != "/my-security" ||
            HelpDestination.Section(HelpContext.Topic("workers")!) != "Maintenance")
            throw new Exception("Incorrect guide destination or permissions");
        Ask("How do I create a cluster?");
        if (Ask("cool, thanks!").Note != "You’re welcome!" || Ask("where is it?").Topic?.Id != "create")
            throw new Exception("Acknowledgement lost conversational context");
        if (Ask("what's the f5 stuff I see in this app?").Topic?.Answer.Contains("external load balancer") != true ||
            Ask("do I need that?").Topic?.Answer.Contains("leave the F5 VIP blank") != true ||
            Ask("tell me more").Topic?.Answer.Contains("AS3") != true)
            throw new Exception("F5 explanation or follow-up missing");
        if (Ask("What is Kyverno?").Topic?.Answer.Contains(AddOn.Get("kyverno").Impact) != true ||
            Ask("which version is it?").Topic?.Answer.Contains(AddOn.Get("kyverno").Version) != true ||
            Ask("What token does Flux need?").Topic?.Id != "gitops" ||
            Ask("Thanks, what does cooldown mean?").Topic != FieldGuide.Cooldown)
            throw new Exception("Field, catalog or topic routing failed");
        page.Set("create", "Standalone host");
        var chat = new Conversation();
        chat.Show(true);
        chat.Ask("why is DRS disabled?", page);
        if (chat.Read().History.Single().Reply.Note != "Standalone host") throw new Exception("Placement context lost");
        chat.Ask("where is it?", page);
        if (chat.Read().History.Last().Reply.Topic?.Id != "drs") throw new Exception("Follow-up lost");
        chat.Draft("secret=example");
        chat.Ask("token: example", page);
        if (chat.Read().History.Length != 2 || chat.Read().Draft != "") throw new Exception("Sensitive input retained");
        Parallel.For(0, 25, _ => chat.Ask("add workers", page));
        chat.Show(false);
        if (chat.Read().History.Length != 12 || chat.Read().Open) throw new Exception("History bound failed");
        chat.Clear();
        if (chat.Read().History.Length != 0) throw new Exception("Clear failed");
        Console.WriteLine($"PASS Ask TCM {topics.Length} topics, {cases.Count} question checks, context, history and redaction. Cold initialization {training:F1} ms, {topics.Length + cases.Count} queries {duration:F1} ms");
    }
}
