using System.Text.RegularExpressions;

namespace Manager;

// Product identity and runtime facts are authoritative here, even without a model.
internal static class AssistantProfile
{
    private const string Identity = "I’m Ask TCM, your local guide to Talos Cluster Manager. I can explain a setting, help you plan a cluster or point you to the right screen. You’re in charge of making changes.";
    private const string Product = "This is Talos Cluster Manager, or TCM for short. It helps you create and manage Talos Kubernetes clusters on VMware vCenter.";

    internal static string? Respond(ref string text, bool enhanced)
    {
        var phrase = Regex.Replace(text, @"[^a-z0-9]+", " ").Trim();
        var greeting = Regex.Match(phrase, @"^(?:hey|hi|hello|howdy|good (?:morning|afternoon|evening))(?: there)?(?: ask tcm| tcm)?(?: |$)");
        var rest = phrase[greeting.Length..];
        if (greeting.Success && rest == "")
            return "Hey! I’m Ask TCM. What are we working on today?";
        if (greeting.Success) text = rest;

        if (Regex.IsMatch(rest, @"^(?:how (?:goes it|are you(?: doing)?|(?:s|is) it going|you doing)|what s up|how are things)(?: today| buddy| friend)?$"))
            return "All good here. I’ve got the TCM guide handy. What are we tackling?";
        if (Regex.IsMatch(rest, @"^(?:who (?:are you|am i talking to)|what (?:are you|s your name|is your name|can you do)|introduce yourself|tell me about yourself|help)$"))
            return Identity;

        // Allow conversational phrasing but keep unrelated subjects such as cluster names in guide search.
        var words = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        words.ExceptWith(["a", "an", "the", "please", "can", "could", "would", "tell", "me", "i", "what", "which", "is", "are",
            "s", "do", "does", "this", "that", "of", "for", "on", "here", "in", "about", "currently", "your", "you"]);
        if (words.Overlaps(["app", "application", "product", "software", "tcm"]) &&
            words.IsSubsetOf(["app", "application", "product", "software", "tcm", "name", "called", "stand", "mean", "using", "am", "version", "build", "running"]))
            return words.Overlaps(["version", "build"]) ? $"You’re running Talos Cluster Manager {ReleaseSource.ManagerBuild}." : Product;
        if (words.Overlaps(["model", "llm", "granite", "ai", "rag", "inference"]) &&
            words.IsSubsetOf(["model", "language", "large", "llm", "granite", "ai", "rag", "inference", "engine", "runtime", "using", "use", "run", "running", "powers", "powered", "by", "behind", "version", "name", "local", "offline", "just", "how", "work", "tcm", "ask", "chatbot"]))
            return enhanced
                ? $"I use {Granite.ModelName} ({Granite.Quantization}) locally with llama.cpp {Granite.Release}. I search the TCM guide, use Granite to rephrase unclear questions and highlight relevant passages, and show the reviewed text."
                : "I’m using TCM’s built-in search and topic classifier. Granite is off. An administrator can enable it under Local AI in this panel.";
        return null;
    }
}
