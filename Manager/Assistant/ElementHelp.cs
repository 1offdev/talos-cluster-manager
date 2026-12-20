using System.Text.RegularExpressions;

namespace Manager;

// Treat the browser snapshot as untrusted display data. Only the built-in guide supplies
// navigation and follow-up topics. Never send snapshots to inference or tool execution.
internal sealed record ElementHelp(string? Kind, string? Label, string? Help, string? Topic,
    string? Value, string? Context, bool Disabled, bool Required, bool ReadOnly, bool Private,
    int? Minimum, int? Maximum)
{
    private static bool Safe(string? text, int limit) => !string.IsNullOrWhiteSpace(text) &&
        text.Length <= limit && !text.Any(char.IsControl) && !Conversation.Sensitive(text);

    private HelpTopic? Guide => HelpContext.Topic(Topic);
    internal string Name => Safe(Label, 90) ? Label! : Guide is { } entry && entry.Id.StartsWith("field:") ?
        entry.Title : Kind switch
        {
            "button" => "Button", "link" => "Link", "select" => "Dropdown", "checkbox" => "Checkbox",
            "input" => "Field", "summary" => "Expandable section", "heading" => "Heading",
            "table" => "Table", "status" => "Status", "output" => "Output", _ => "Page content"
        };

    internal HelpReply Explain(HelpContext page, string question)
    {
        var topic = Guide;
        List<string> notes = [];
        if (Disabled) notes.Add("This control is disabled." + (Kind == "navigation" ? " Connect to vCenter to enable infrastructure navigation." : ""));
        if (ReadOnly) notes.Add("This field is read-only.");
        if (Required) notes.Add("This field is required.");
        var visible = !Private && (Value == "" || Safe(Value, 160) && !Value!.Contains("://") &&
            Regex.IsMatch(Value, @"^[\p{L}\p{N} .+()·/–—→_:%°,\[\]-]+$"));
        if (visible)
        {
            notes.Add(Value switch
            {
                "" => "No value is set.",
                "—" => "There is no current measurement or recorded value.",
                _ when Kind is "input" or "select" or "checkbox" => $"Current setting is {Value}.",
                _ => $"Displayed value is {Value}."
            });
            if (Minimum is >= 0 && Maximum is <= 10000000 && Minimum <= Maximum)
            {
                var proposed = Regex.Match(question, @"\b(?:to|use|choose|try|set it at)\s+([0-9]{1,9})\b(?![.,][0-9])", RegexOptions.IgnoreCase);
                if (proposed.Success && int.TryParse(proposed.Groups[1].Value, out int number))
                    notes.Add(number < Minimum || number > Maximum
                        ? $"{number} is outside the allowed range of {Minimum}–{Maximum}."
                        : $"{number} is within the field range of {Minimum}–{Maximum}.");
                else notes.Add($"Allowed range is {Minimum}–{Maximum}.");
            }
        }
        else if (Private || Value != null) notes.Add("The field value is excluded from chat.");
        if (Safe(Help, 420)) notes.Add(Help!);
        if (topic?.Id == "drs" && page.Separation != null) notes.Add(page.Separation);
        var plan = SelectionContext.Explain(Context, question, topic);
        if (plan != null) notes.Insert(0, plan);
        if (plan != null && topic == null && !visible && !Safe(Help, 420))
            return new(null, [FieldGuide.WorkerRAM, FieldGuide.ControlPlaneRAM, FieldGuide.DiskPerVM], plan, LocalStatus: $"Selected · {Name}");
        if (topic == null && !Safe(Help, 420) && !visible)
        {
            notes.Add(Kind switch
            {
                "summary" => "Expand this section to see more settings or instructions.",
                "table" => "Read this entry with its column heading. Row contents stay out of chat.",
                "output" => "This area displays commands or output. I don’t read its contents.",
                "status" => "This shows application state. I can explain the page, but I can’t diagnose the message from its contents.",
                "link" => "This link was left unopened. I can explain the surrounding page.",
                "button" => "No action ran. I don’t have instructions for this specific button.",
                "checkbox" => "This switch changes a setting. Select its label or name the setting to check what enabling it affects.",
                "select" => "This dropdown chooses one of the available options. Ask about the option by name for more detail.",
                _ => "I couldn’t identify a specific setting here. Try its label or the control itself."
            });
            if (question.Length == 0)
                return new(null, page.Suggestions(), string.Join(" ", notes), LocalStatus: $"Selected · {Name}");
            var answer = page.Answer(question, null);
            return answer with { LocalStatus = $"Selected · {Name}", Note = Private ? "The field value is excluded from chat." : answer.Note };
        }

        // A specific question can bring in a second guide, e.g. quorum when a worker is selected.
        if (plan == null && question.Length > 0 && page.Answer(question, topic).Topic is { } related && related != topic &&
            related.Id != page.Page && HelpEngine.Words(question).Intersect(HelpEngine.Words(related.Title)).Any())
        {
            if (topic != null) notes.Add(topic.Answer);
            topic = related;
        }
        return new(topic, [], notes.Count == 0 ? null : string.Join(" ", notes), LocalStatus: $"Selected · {Name}");
    }
}
