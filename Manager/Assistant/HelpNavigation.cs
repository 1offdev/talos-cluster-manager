namespace Manager;

// The guide can select a screen. Neither the question nor model output supplies a URL or an action.
internal sealed record HelpDestination(string Label, string Url, string? View = null)
{
    internal static string? Section(HelpTopic topic)
    {
        if (!topic.Source.StartsWith("Deployment details", StringComparison.Ordinal)) return null;
        var section = topic.Source.Split(" → ").ElementAtOrDefault(1);
        return section is "Virtual machines" or "Maintenance" or "Talos OS" or "Teardown" or "Activity" or
            "Talos dashboard" or "Health" or "Security" or "Integrations" ? section : "Overview";
    }

    internal static HelpDestination? For(HelpTopic topic, bool admin, bool terminal, bool connected)
    {
        if (topic.Id is "passkeys" or "sessions") return new("My security", "/my-security");
        if (topic.Id == "terminal") return terminal ? new("Terminal", "/terminal") : null;
        if (!admin) return Section(topic) != null ? new("Assigned clusters", "/") : null;

        HelpDestination Dashboard(string label, string view) =>
            !connected && view != "Connection" ? new("vCenter settings first", "/?view=Connection", "Connection")
                : new(label, "/?view=" + view, view);

        return topic.Id switch
        {
            "service" => new("Prepare vCenter", "/vcenter-setup"),
            "backup" or "managerrestore" or "etcd" => new("Backups", "/backups"),
            "sso" => new("Single sign-on", "/security"),
            "directory" => new("Directory search", "/security/directory"),
            "users" => new("Users", "/users"),
            "groups" => new("Groups", "/groups"),
            "logs" => new("Logs", "/logs"),
            "audit" => new("Audit log", "/audit"),
            "updates" => new("Software updates", "/updates"),
            "sources" or "cache" => new("Software sources", "/sources"),
            "vip" => Dashboard("VIP pool", "Vips"),
            "recovery" => Dashboard("Recovery", "Recovery"),
            "machines" => Dashboard("Machines", "Machines"),
            "fleet" => Dashboard("Fleet health", "Review"),
            "gitops" => Dashboard("GitOps", "GitOps"),
            "alerts" or "notifications" => Dashboard("Clusters", "Clusters"),
            "create" => Dashboard("New cluster", "Create"),
            _ => topic.Source.Split(" → ")[0] switch
            {
                "Create cluster" => Dashboard("New cluster", "Create"),
                "VIP pool" => Dashboard("VIP pool", "Vips"),
                "vCenter settings" or "vCenter settings · Backups" => Dashboard("vCenter settings", "Connection"),
                "Deployment details" => Dashboard("Clusters", "Clusters"),
                _ => null
            }
        };
    }
}

internal sealed partial class HelpContext
{
    internal Func<string, Task>? OpenView { get; set; }
    internal bool Connected { get; private set; }
    internal void Connection(bool connected)
    {
        if (Connected == connected) return;
        Connected = connected;
        Changed?.Invoke();
    }

    internal Func<string, Task>? OpenSection { get; private set; }
    internal string[] Sections { get; private set; } = [];
    internal void BindSections(Func<string, Task> open, string[] sections)
    {
        if (OpenSection == open && Sections.SequenceEqual(sections)) return;
        OpenSection = open;
        Sections = sections;
        Changed?.Invoke();
    }

    internal void UnbindSections(Func<string, Task> open)
    {
        if (OpenSection != open) return;
        OpenSection = null;
        Sections = [];
        Changed?.Invoke();
    }
}
