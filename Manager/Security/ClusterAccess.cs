using System.Security.Claims;
using Microsoft.EntityFrameworkCore;

namespace Manager;

[Flags]
public enum ClusterAction
{
    None = 0,
    View = 1,
    Monitor = 2,
    Logs = 4,
    DownloadKubeconfig = 8,
    DownloadTalosconfig = 16,
    Retry = 32,
    Cancel = 64,
    Upgrade = 128,
    Rollback = 256,
    Maintain = 512,
    Destroy = 1024,
    Scale = 2048,
    Replace = 4096
}

public static class ClusterAccess
{
    public static readonly (ClusterAction Action, string Label)[] Choices =
    [
        (ClusterAction.View, "View cluster and activity"),
        (ClusterAction.Monitor, "Monitor health and workloads"),
        (ClusterAction.Logs, "Read service logs"),
        (ClusterAction.DownloadKubeconfig, "Download kubeconfig"),
        (ClusterAction.DownloadTalosconfig, "Download talosconfig"),
        (ClusterAction.Retry, "Retry deployment"),
        (ClusterAction.Cancel, "Stop deployment, teardown or Talos update"),
        (ClusterAction.Upgrade, "Upgrade Talos or Kubernetes"),
        (ClusterAction.Rollback, "Roll back Talos"),
        (ClusterAction.Maintain, "Maintain nodes"),
        (ClusterAction.Scale, "Add or remove workers"),
        (ClusterAction.Replace, "Replace nodes"),
        (ClusterAction.Destroy, "Tear down cluster")
    ];

    internal static readonly ClusterAction All = Choices.Aggregate(ClusterAction.None, (current, item) => current | item.Action);

    internal static IQueryable<LocalAccount> Current(this Store db, ClaimsPrincipal principal)
    {
        var id = principal.FindFirstValue("local");
        var revision = principal.FindFirstValue("revision");
        return db.Accounts.Where(a => a.Id == id && a.Enabled && a.Revision == revision);
    }

    internal static IQueryable<ClusterGrant> Visible(this Store db, ClaimsPrincipal principal, Sessions sessions)
    {
        var id = principal.FindFirstValue("local");
        var provider = principal.FindFirstValue("sso");
        var matched = sessions.GroupRevisions(principal);
        var owners = db.AccessGroups.Where(group => group.Enabled &&
            (group.Mapping == null && db.GroupMembers.Any(m => m.GroupId == group.Id && m.AccountId == id)
             || group.Mapping != null && provider != null && group.Provider == provider && matched.Contains(group.Revision)))
            .Select(group => group.Id);
        return db.Grants.Where(g => db.Current(principal).Any() &&
            (g.AccountId == id || owners.Contains(g.AccountId)) &&
            (g.Actions & ClusterAction.View) != 0 && (g.ExpiresUtc == null || g.ExpiresUtc > DateTime.UtcNow));
    }

    // Multiple flags allow any of the given actions, e.g. reading a shared upgrade/rollback review.
    internal static async Task<bool> Allows(Store db, Sessions sessions, ClaimsPrincipal user, int id, ClusterAction any) =>
        sessions.Valid(user) || sessions.ClusterAdmin(user) && await db.Current(user).AnyAsync(a => a.ClusterAdmin) || sessions.Authenticated(user) &&
        await db.Visible(user, sessions).AnyAsync(g => g.JobId == id && (g.Actions & any) != 0);
}

[Index(nameof(Name), IsUnique = true)]
[Index(nameof(Issuer), nameof(Subject), IsUnique = true)]
public sealed class LocalAccount
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public required string Name { get; set; }
    // An empty hash is the absence of a local credential. Existing password hashes stay valid.
    public string Hash { get; set; } = "";
    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public bool SsoOnly => Hash.Length == 0;
    public string? Issuer { get; set; }
    public string? Subject { get; set; }
    public bool ClusterAdmin { get; set; }
    public bool Enabled { get; set; } = true;
    [System.ComponentModel.DataAnnotations.ConcurrencyCheck]
    public string Revision { get; set; } = Guid.NewGuid().ToString("N");
}

[PrimaryKey(nameof(AccountId), nameof(JobId))]
public sealed class ClusterGrant
{
    public required string AccountId { get; set; }
    public int JobId { get; set; }
    public ClusterAction Actions { get; set; }
    public DateTime? ExpiresUtc { get; set; }
}
