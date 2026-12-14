using Manager;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.EntityFrameworkCore;

internal static class ProfileChecks
{
    public static async Task Run(string root)
    {
        Store Open() => new(new DbContextOptionsBuilder<Store>().UseSqlite($"Data Source={root}/profiles.db").Options);
        var profile = new EnvironmentProfile("Dev", new("dc", "compute", "pool", "store", "net", "folder"), 2, 4, 4, 8, 50);
        var inventory = new Inventory([new("dc", "DC")], [new("compute", "Compute")], [new("pool", "Pool")],
            [new("store", "Store")], [new("net", "Network")], [new("folder", "Folder")]);
        profile.Validate(inventory);
        try
        {
            profile.Validate(inventory with { Pools = [new("other", "Pool")] });
            throw new Exception("Accepted stale resource pool ID.");
        }
        catch (SafeError) { }

        await using (var db = Open())
        {
            await db.Database.EnsureCreatedAsync();
            db.Jobs.Add(new Job { Name = "existing", Vip = "192.0.2.1" });
            await db.SaveChangesAsync();
            await Profiles.Initialize(db);
            await Profiles.Save(db, "lab", profile, null);
        }
        await using (var db = Open())
        {
            await Profiles.Initialize(db);
            if ((await Profiles.List(db, "lab")).Single() != profile || (await Profiles.List(db, "other")).Length != 0 ||
                (await db.Jobs.SingleAsync()).Name != "existing")
                throw new Exception("Profile persistence or isolation failed.");
            await Profiles.Save(db, "lab", profile with { Disk = 80 }, profile);
            var layout = new ProfileTopology(1, 0, true, false, [new("runner", 2, 4, 8, 60, Pool: "pool")]);
            var updated = profile with { Disk = 80, Layout = layout };
            updated.Validate(inventory);
            await Profiles.Save(db, "lab", updated, profile with { Disk = 80 });
            if ((await Profiles.List(db, "lab")).Single().Layout?.Groups.Single() != layout.Groups.Single())
                throw new Exception("Worker group profile lost.");
            try
            {
                await Profiles.Save(db, "lab", profile with { Disk = 90 }, profile);
                throw new Exception("Stale profile update succeeded.");
            }
            catch (SafeError) { }
            if ((await Profiles.List(db, "lab")).Single().Disk != 80) throw new Exception("Profile update lost.");
        }
        Console.WriteLine("PASS profile persistence, endpoint isolation, stale selection and concurrent updates.");
        await InterruptedPool(root);
    }

    private static async Task InterruptedPool(string root)
    {
        using var services = new ServiceCollection().AddDbContextFactory<Store>(options =>
            options.UseSqlite($"Data Source={root}/pool.db")).BuildServiceProvider();
        var factory = services.GetRequiredService<IDbContextFactory<Store>>();
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        var plan = new Plan("lab", "192.0.2.1", new(Pool: "ResourcePool:resgroup-1"),
            NewPool: new PoolRequest("Dedicated", "ResourcePool:resgroup-1", Creating: true));
        db.Jobs.Add(new Job { Name = plan.Name, Vip = plan.Vip, Plan = plan, Status = "Running" });
        await db.SaveChangesAsync();
        var fake = new Fixture();
        var vault = new Vault(DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(root, "pool-keys"))));
        var worker = new Dispatcher(new Scratch(root), factory, vault, fake, fake, NullLogger<Dispatcher>.Instance);
        await worker.Next(default);
        var job = await db.Jobs.AsNoTracking().SingleAsync();
        if (job.Status != "Paused" || job.Error?.Contains("Dedicated under ResourcePool:resgroup-1") != true || fake.Imports != 0)
            throw new Exception("Interrupted pool creation did not pause with the matching recovery instruction.");
        Console.WriteLine("PASS interrupted child pool creation pauses with recovery instructions.");
    }
}
