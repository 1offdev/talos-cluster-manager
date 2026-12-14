using System.Net.Http.Json;

namespace Manager;

internal sealed record AlertMessage(string Id, string Cluster, string Rule, string Action, DateTimeOffset At)
{
    private string Description => Rule switch
    {
        "test" => "Test notification from Talos Cluster Manager",
        "api" => "Kubernetes API unavailable or unready",
        "nodes" => "Expected nodes missing or unready",
        "etcd" => "etcd status unavailable or members disagree",
        "services" => "Talos service failure",
        "pods" => "Workload pods unready",
        "inventory" => "Missing or powered-off VMs",
        "cert" => "Client certificate renewal due",
        "cpu" => "CPU threshold reached",
        "memory" => "Memory threshold reached",
        "integrations" => "Integration health or GitOps sync needs attention",
        "monitor" => "Monitoring sample unavailable",
        _ => ActivityNotifications.Description(Rule) ?? "Cluster notification"
    };

    internal JsonContent Content(string format)
    {
        var title = $"Talos · {Action} · {Cluster}";
        var details = $"{Description} ({Rule}) · {At.UtcDateTime:u} · {Id}";
        return format switch
        {
            "JSON" => JsonContent.Create(this),
            "Slack" => JsonContent.Create(new { text = title + "\n" + details, mrkdwn = false, unfurl_links = false, unfurl_media = false }),
            "Teams" => JsonContent.Create(new
            {
                type = "message",
                attachments = new[]
                {
                    new
                    {
                        contentType = "application/vnd.microsoft.card.adaptive",
                        content = new
                        {
                            type = "AdaptiveCard", version = "1.2",
                            body = new object[]
                            {
                                new { type = "TextBlock", text = title, weight = "Bolder", wrap = true },
                                new { type = "TextBlock", text = details, wrap = true }
                            }
                        }
                    }
                }
            }),
            _ => throw new SafeError("Choose a supported webhook format.")
        };
    }
}
