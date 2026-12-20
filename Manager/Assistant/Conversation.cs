using System.Security.Claims;
using System.Text.RegularExpressions;

namespace Manager;

public sealed partial class Sessions
{
    internal Conversation? Assistant(ClaimsPrincipal principal) =>
        Authenticated(principal) && active.TryGetValue(principal.FindFirstValue("session")!, out var session)
            ? session.Help : null;
}

internal sealed class Exchange(string question, HelpReply reply)
{
    public string Question { get; } = question;
    public HelpReply Reply { get; } = reply;
}
internal sealed record ChatState(bool Open, Exchange[] History, string Draft = "", bool Thinking = false);

// One bounded conversation per login, shared by that login's browser tabs.
// Changes notify circuits outside the lock. Subscribers always read the latest snapshot.
internal sealed class Conversation
{
    private readonly Lock gate = new();
    private CancellationTokenSource? pending;
    private ChatState state = new(false, []);
    public ChatState Read() { lock (gate) return state; }
    public event Action? Changed;
    public void Show(bool open)
    {
        lock (gate) state = state with { Open = open };
        Changed?.Invoke();
    }

    public void Clear()
    {
        lock (gate)
        {
            pending?.Cancel();
            pending = null;
            state = new(true, []);
        }
        Changed?.Invoke();
    }

    internal static bool Sensitive(string text) => Regex.IsMatch(text,
        @"(?i)-----BEGIN|\bbearer\s+\S+|(?:password|secret|token|api[-_ ]?key)\s*[:=]|://[^\s/]+@|[a-z0-9_/+=-]{36,}");

    public void Draft(string value)
    {
        lock (gate) state = state with { Draft = value.Length <= 320 && !Sensitive(value) ? value : "" };
    }

    public void Ask(string question, HelpContext context, HelpTopic? direct = null) =>
        Begin(question, context, direct, false);

    internal bool Explain(ElementHelp element, HelpContext context, string question = "") =>
        Begin(question == "" ? $"Explain {element.Name}" : question, context, null, false,
            element.Explain(context, question), question == "") != null;

    private (Exchange Turn, HelpTopic? Previous, CancellationTokenSource? Work)? Begin(
        string question, HelpContext context, HelpTopic? direct, bool enhanced, HelpReply? selection = null, bool preserveDraft = false)
    {
        question = question.Trim();
        if (question.Length is 0 or > 320 || Sensitive(question)) return null;
        Exchange turn;
        HelpTopic? previous;
        CancellationTokenSource? work;
        lock (gate)
        {
            if (pending != null) return null;
            previous = state.History.LastOrDefault(t => t.Reply.Topic != null)?.Reply.Topic;
            var reply = selection ?? (direct != null ? new HelpReply(direct, []) : context.Answer(question, previous, enhanced));
            if (selection == null && reply.Topic?.Id == "drs" && context.Separation != null)
                reply = reply with { Note = context.Separation };
            var infer = enhanced && direct == null &&
                (reply.Topic != null || reply.Uncertain);
            work = pending = infer ? new() : null;
            turn = new(question, reply);
            state = new(true, [.. state.History.TakeLast(11), turn], preserveDraft ? state.Draft : "", Thinking: infer);
        }
        Changed?.Invoke();
        return (turn, previous, work);
    }

    internal async Task AskAsync(string question, HelpContext context, HelpTopic? direct, Granite model)
    {
        if (Begin(question, context, direct, model.Enabled) is not { Work: { } work } request) return;
        using (work)
        {
            HelpReply reply;
            try { reply = await model.Answer(request.Turn.Question, request.Previous, request.Turn.Reply, work.Token); }
            catch (Exception) when (work.IsCancellationRequested) { return; }
            lock (gate)
            {
                if (pending != work) return;
                pending = null;
                state = state with { Thinking = false, History = [.. state.History[..^1], new(request.Turn.Question, reply)] };
            }
            Changed?.Invoke();
        }
    }
}

// Each circuit has its own page and placement context, even when conversation is shared.
internal sealed partial class HelpContext
{
    public string? Page { get; private set; }
    public string? Separation { get; private set; }
    public event Action? Changed;
    public void Set(string page, string? separation = null)
    {
        if (Page == page && Separation == separation) return;
        (Page, Separation) = (page, separation);
        Changed?.Invoke();
    }

    public static HelpTopic? Topic(string? key) => References.All.FirstOrDefault(t => t.Id == key);
    public HelpReply Answer(string question, HelpTopic? previous, bool enhanced = false)
    {
        var text = question.ToLowerInvariant().TrimEnd('?', '.', '!', ' ');
        var phrase = Regex.Replace(text, @"[^a-z0-9]+", " ").Trim();
        if (Regex.IsMatch(phrase, @"^(?:(?:ok|okay|cool|great|nice|awesome|perfect|got it|thank you|thanks|thx|cheers|that helps|much appreciated|sweet|sounds good|noice|very much|a lot|so much) ?)+$", RegexOptions.NonBacktracking))
            return new(null, [], phrase.Contains("thank") || phrase.Contains("thx") ? "You’re welcome!" : "Glad that helped.");
        if (AssistantProfile.Respond(ref text, enhanced) is { } response)
            return new(null, Suggestions(), response);
        if (text is "what is this" or "explain this page" or "what can i do here" or "where am i" or "help with this page")
            return new(Topic(Page), Suggestions(), Topic(Page) == null ? "Try one of these topics." : null);
        if (previous != null && text is "where" or "where is that" or "where do i find it" or "where do i do that" or "where is it")
            return new(previous with { Answer = $"Open {previous.Source}. Available controls depend on your account permissions." }, []);
        if (References.Resolve(text, previous) is { } reference) return reference;
        if (previous?.Id == "workers" && Regex.IsMatch(text, @"\b(auto|automatically|automatic|automate)\b"))
            return new(Topic("autoscaling"), []);
        if (previous != null && text is "tell me more" or "what else" or "more")
        {
            var related = HelpEngine.Shared.Ask(previous.Title).Related;
            return new(null, related.Length == 0 ? Suggestions() : related, "Choose a related question to explore.");
        }
        var reply = HelpEngine.Shared.Ask(text, Page, previous?.Id);
        return reply.Topic == null && reply.Related.Length == 0 ? reply with { Related = Suggestions() } : reply;
    }

    public HelpTopic[] Suggestions() => new[] { Page, Page switch
        {
            "create" => "drs", "workers" => "autoscaling", "vcenter" => "tls", "sso" => "directory",
            "backup" => "managerrestore", "vip" => "gateway", "maintenance" => "workers", _ => "create"
        }, "vip", "workers", "backup" }.Distinct().Select(Topic).OfType<HelpTopic>().Take(3).ToArray();
}
