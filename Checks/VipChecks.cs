using Manager;
using Microsoft.EntityFrameworkCore;

static class VipChecks
{
    public static async Task Run(string path)
    {
        var options = new DbContextOptionsBuilder<Store>().UseSqlite($"Data Source={path}/vip.db").Options;
        await using var db = new Store(options);
        await db.Database.EnsureCreatedAsync();
        await db.Database.ExecuteSqlRawAsync("DROP TABLE Vips");
        var existing = new Job
        {
            Name = "sample",
            Vip = "192.0.2.1",
            Status = "Cancelled",
            Nodes = [new("worker", false, "vm-1", "192.0.2.2")]
        };
        db.Add(existing);
        await db.SaveChangesAsync();
        await VipPool.Initialize(db);
        if (await db.Vips.AnyAsync()) throw new Exception("Legacy deployment was implicitly approved");
        await Reject(() => VipPool.Add(db, "192.0.2.1, 127.0.0.1"));
        if (await db.Vips.AnyAsync()) throw new Exception("Invalid batch partially added");
        if (await VipPool.Add(db, "192.0.2.1,192.0.2.2\n192.0.2.3 192.0.2.4 192.0.2.1") != 4)
            throw new Exception("Batch import failed");
        await using var reopened = new Store(options);
        await VipPool.Initialize(reopened);
        if (await VipPool.Add(reopened, "192.0.2.1") != 0) throw new Exception("Duplicate VIP");
        var samples = new Dictionary<int, Readiness>();
        foreach (var ip in new[] { "192.0.2.1", "192.0.2.2", "192.0.2.99" })
            await Reject(() => VipPool.RequireAvailable(reopened, ip, samples));
        existing.Status = "Complete";
        await db.SaveChangesAsync();
        samples[existing.Id] = new(DateTime.UtcNow, "Ready", new(), 1) { Addresses = ["192.0.2.3"] };
        await Reject(() => VipPool.RequireAvailable(reopened, "192.0.2.3", samples));
        await VipPool.RequireAvailable(reopened, "192.0.2.4", samples);
        await using (var import = new Store(options))
        {
            await using var tx = await import.Database.BeginTransactionAsync();
            var owners = await VipPool.Owners(import);
            foreach (var ip in new[] { "192.0.2.1", "192.0.2.2", "192.0.2.3" })
                await Reject(() => VipPool.RegisterImport(import, ip, owners, samples, default));
            await VipPool.RegisterImport(import, "192.0.2.4", owners, samples, default);
            await VipPool.RegisterImport(import, "192.0.2.99", owners, samples, default);
            await import.SaveChangesAsync();
            if (await import.Vips.CountAsync() != 5) throw new Exception("Expected only one new reservation");
            await tx.RollbackAsync();
        }
        if (await reopened.Vips.AnyAsync(v => v.Address == "192.0.2.99")) throw new Exception("Failed import left a VIP");
        var extra = new Plan("sample", existing.Vip, new(), GatewayVip: "192.0.2.4", F5Vip: "192.0.2.5");
        await Reject(() => VipPool.RequirePlan(reopened, extra with { Vip = "192.0.2.4" }, samples));
        existing.Plan = extra;
        await db.SaveChangesAsync();
        await Reject(() => VipPool.RequireAvailable(reopened, "192.0.2.4", samples));
        if (!VipPool.Resolve(["192.0.2.5"], await VipPool.Owners(reopened), samples).Single().Uses.Single().Contains("F5"))
            throw new Exception("Missing F5 reservation");
        existing.Status = "Destroyed";
        await db.SaveChangesAsync();
        var entries = VipPool.Resolve(await reopened.Vips.Select(v => v.Address).ToArrayAsync(), await VipPool.Owners(reopened), samples);
        if (entries.Length != 4 || entries.Any(e => !e.Available)) throw new Exception("Historical IP held");
        Console.WriteLine("PASS VIP upgrade, explicit approval, persistence, duplicate handling, node conflicts and release");
    }

    private static async Task Reject(Func<Task> action)
    {
        try { await action(); }
        catch (SafeError) { return; }
        throw new Exception("Accepted invalid or unavailable VIP");
    }
}
