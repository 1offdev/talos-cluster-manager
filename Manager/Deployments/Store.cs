using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection;

namespace Manager;

public class Store(DbContextOptions<Store> options) : DbContext(options)
{
    internal DbSet<AccessGroup> AccessGroups => Set<AccessGroup>();
    internal DbSet<GroupMember> GroupMembers => Set<GroupMember>();
    public DbSet<LocalAccount> Accounts => Set<LocalAccount>();
    public DbSet<ClusterGrant> Grants => Set<ClusterGrant>();
    public DbSet<Admin> Admins => Set<Admin>();
    public DbSet<ReservedVip> Vips => Set<ReservedVip>();
    public DbSet<Job> Jobs => Set<Job>();
    internal DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();
}

public class Admin
{
    public int Id { get; set; } = 1;
    public required string Hash { get; set; }
    public string? Credentials { get; set; }
}

[Index(nameof(Name), IsUnique = true)]
[Index(nameof(Vip), IsUnique = true)]
public class Job
{
    public int Id { get; set; }
    public required string Name { get; set; }
    public required string Vip { get; set; }
    public string Intent { get; set; } = "";
    public string Resources { get; set; } = "[]";
    public string Journal { get; set; } = "[]";
    [NotMapped] public Plan Plan { get => JsonSerializer.Deserialize<Plan>(Intent)!; set => Intent = JsonSerializer.Serialize(value); }
    [NotMapped] public Node[] Nodes { get => JsonSerializer.Deserialize<Node[]>(Resources)!; set => Resources = JsonSerializer.Serialize(value); }
    [NotMapped] public string[] History => JsonSerializer.Deserialize<string[]>(Journal)!;
    public DateTime Updated { get; set; } = DateTime.UtcNow;
    public string Step { get; set; } = "Awaiting worker";
    [System.ComponentModel.DataAnnotations.ConcurrencyCheck] public string Status { get; set; } = "Queued";
    public string? Error { get; set; }
    public string? Importing { get; set; }
    public bool BootstrapStarted { get; set; }
    public bool BootstrapConfirmed { get; set; }
    public string? Secrets { get; set; }
    public string? Generated { get; set; }
    [NotMapped] public bool HasTalosconfig { get; init; }
    [NotMapped] public ClusterAction Permissions { get; set; }
    [NotMapped] public DateTime? GrantExpiresUtc { get; set; }
    public bool Allows(ClusterAction any) => (Permissions & any) != 0;
    [NotMapped] public bool HasKubeconfig { get; init; }
    public string? Kubeconfig { get; set; }
    public string? Talosconfig { get; set; }

    [NotMapped]
    public bool CanDestroy =>
        (Status is "Complete" or "Paused" or "Cancelled" or "Teardown paused") &&
        !Plan.Imported && Importing == null && Nodes.Any(n => n.Id != null);

    public void Record(string outcome)
    {
        Updated = DateTime.UtcNow;
        Journal = JsonSerializer.Serialize(History.Append($"{Updated:yyyy-MM-dd HH:mm:ss} UTC · {outcome}"));
    }
}

public class Vault(IDataProtectionProvider provider)
{
    public string Seal(string purpose, string value) => provider.CreateProtector(purpose).Protect(value);
    public string Open(string purpose, string value) => provider.CreateProtector(purpose).Unprotect(value);
    public Connection Read(Admin admin, string? endpoint = null)
    {
        var all = Connections(admin);
        return (endpoint == null ? all.FirstOrDefault() : all.SingleOrDefault(c => c.Url == endpoint))
            ?? throw new SafeError("The bound vCenter connection is unavailable. Restore it before proceeding.");
    }

    internal Connection[] Connections(Admin admin)
    {
        if (admin.Credentials == null) return [];
        var raw = Open("vcenter", admin.Credentials);
        // Legacy records and jobs without a binding always resolve to the first endpoint.
        return raw.StartsWith('[') ? JsonSerializer.Deserialize<Connection[]>(raw)! : [JsonSerializer.Deserialize<Connection>(raw)!];
    }
}
