using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Buffers.Binary;
using Microsoft.EntityFrameworkCore;

namespace Manager;

public class ReservedVip
{
    [Key] public required string Address { get; init; }
}

public record VipEntry(string Address, string[] Uses)
{
    public bool Available => Uses.Length == 0;
}

internal static class VipPool
{
    public static async Task Initialize(Store db)
    {
        // EnsureCreated does not add tables to installations with an existing database.
        await using var tx = await db.Database.BeginTransactionAsync();
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE IF NOT EXISTS Vips (Address TEXT NOT NULL PRIMARY KEY)");
        await tx.CommitAsync();
    }

    public static void Validate(string address)
    {
        if (!IPAddress.TryParse(address, out var ip) || ip.GetAddressBytes().Length != 4 || ip.ToString() != address ||
            ip.GetAddressBytes()[0] is 0 or 127 or >= 224 || address.StartsWith("169.254."))
            throw new SafeError("Enter reserved unicast IPv4 addresses. Check each line. No addresses were added.");
    }

    public static async Task<int> Add(Store db, string text)
    {
        var addresses = text.Split([',', ' ', '\n', '\r', '\t', ';'], StringSplitOptions.RemoveEmptyEntries).Distinct().ToArray();
        if (addresses.Length is 0 or > 256) throw new SafeError("Enter 1–256 addresses per batch.");
        foreach (var address in addresses) Validate(address);
        await using var tx = await db.Database.BeginTransactionAsync();
        var added = 0;
        foreach (var address in addresses)
            added += await db.Database.ExecuteSqlAsync($"INSERT OR IGNORE INTO Vips (Address) VALUES ({address})");
        await tx.CommitAsync();
        return added;
    }

    public static VipEntry[] Resolve(IEnumerable<string> addresses, IEnumerable<Job> jobs, IReadOnlyDictionary<int, Readiness> samples)
    {
        var uses = new Dictionary<string, HashSet<string>>();
        void Record(string ip, string reason)
        {
            if (!uses.TryGetValue(ip, out var owners)) uses[ip] = owners = [];
            owners.Add(reason);
        }
        foreach (var job in jobs.Where(j => j.Status != "Destroyed"))
        {
            Record(job.Vip, $"{job.Name} · cluster VIP");
            if (job.Intent.Length > 0)
            {
                var plan = job.Plan;
                if (plan.GatewayVip != null) Record(plan.GatewayVip, $"{job.Name} · Gateway");
                if (plan.F5Vip != null) Record(plan.F5Vip, $"{job.Name} · F5 virtual server");
            }
            var nodes = job.Nodes.Where(n => !n.Removed && n.Ip != null).ToArray();
            foreach (var node in nodes) Record(node.Ip!, $"{job.Name} · {node.Name}");
            if (samples.TryGetValue(job.Id, out var sample))
                foreach (var address in sample.Addresses)
                    if (!nodes.Any(n => n.Ip == address))
                        Record(address, $"{job.Name} · Kubernetes node");
        }
        return addresses.OrderBy(a => BinaryPrimitives.ReadUInt32BigEndian(IPAddress.Parse(a).GetAddressBytes()))
            .Select(a => new VipEntry(a, uses.TryGetValue(a, out var owners) ? owners.ToArray() : [])).ToArray();
    }

    public static async Task<Job[]> Owners(Store db) => await db.Jobs.AsNoTracking().Where(j => j.Status != "Destroyed")
        .Select(j => new Job { Id = j.Id, Vip = j.Vip, Name = j.Name, Intent = j.Intent, Resources = j.Resources, Status = j.Status }).ToArrayAsync();

    // Stage the reservation alongside the job so a failed import cannot leave an unused VIP.
    internal static async Task RegisterImport(Store db, string vip, Job[] owners, IReadOnlyDictionary<int, Readiness> samples, CancellationToken ct)
    {
        Validate(vip);
        if (!Resolve([vip], owners, samples).Single().Available)
            throw new SafeError("The detected API VIP is already in use. Review its owner in the VIP pool before importing.");
        if (!await db.Vips.AnyAsync(v => v.Address == vip, ct))
            db.Vips.Add(new ReservedVip { Address = vip });
    }

    public static async Task RequirePlan(Store db, Plan plan, IReadOnlyDictionary<int, Readiness> samples)
    {
        var addresses = new[] { plan.Vip, plan.GatewayVip, plan.F5Vip }.OfType<string>().ToArray();
        if (addresses.Distinct().Count() != addresses.Length)
            throw new SafeError("Select distinct VIPs for the API, Gateway and F5 virtual server.");
        foreach (var address in addresses) await RequireAvailable(db, address, samples);
    }

    public static async Task RequireAvailable(Store db, string address, IReadOnlyDictionary<int, Readiness> samples)
    {
        Validate(address);
        if (!await db.Vips.AnyAsync(v => v.Address == address) ||
            !Resolve([address], await Owners(db), samples).Single().Available)
            throw new SafeError("This VIP is no longer available. Choose another address from the VIP pool.");
    }
}
