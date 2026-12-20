using Manager;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using System.Text.Json;

var root = Directory.CreateTempSubdirectory("manager-check-").FullName;
try
{
    if (args.Contains("--browser"))
    {
        Environment.SetEnvironmentVariable("TALOS_MANAGER_KEYCHAIN", "off");
        Environment.SetEnvironmentVariable("TALOS_MANAGER_HOME", root);
        Environment.SetEnvironmentVariable("TALOS_MANAGER_KEYS", Path.Combine(root, "keys"));
        Console.WriteLine(root);
        if (args.Contains("--accounts") || args.Contains("--access")) await AccountChecks.Seed(root, args.Contains("--terminal"));
        if (args.Contains("--machine")) await MachineChecks.Seed(root, true);
        var fixture = new Fixture { PlacementChoices = args.Contains("--placement"), Failure = args.Contains("--ova") ? "browser-ova" : args.Contains("--import-denial") ? "browser-denial" : "browser", UpgradeDelay = 900 };
        if (args.Contains("--scaled-recovery")) fixture.ScaledRecovery = fixture.Membership = true;
        if (args.Contains("--ova")) fixture.ImageCache = Path.Combine(root, "images");
        if (args.Contains("--maintenance")) await MaintenanceChecks.Seed(root, fixture, args.Contains("--imported"));
        await ManagerHost.Run(["--urls", args.Contains("--access") ? "http://127.0.0.1:5087" : args.Contains("--maintenance") ? "http://127.0.0.1:5095" : args.Contains("--machine") ? "http://127.0.0.1:5096" : args.Contains("--accounts") ? "http://127.0.0.1:5097" : args.Contains("--dual-stack") ? "http://localhost:5098" : args.Contains("--oidc") ? "http://127.0.0.1:5098" : args.Contains("--screens") ? "http://127.0.0.1:5086" : "http://127.0.0.1:5099"], services =>
        {
            if (args.Contains("--oidc") || args.Contains("--accounts")) new SsoChecks().Configure(services);
            services.AddSingleton<ITools>(args.Contains("--machine") ? new MachineTools() : new MonitorTools());
            services.AddSingleton(sp => new ArtifactStore(root, Path.Combine(root, "artifacts"),
                sp.GetRequiredService<Vault>(), sp.GetRequiredService<OperationLog>()));
            services.AddSingleton(new OvaUpload(Path.Combine(root, "images")));
            if (args.Contains("--scaled-recovery"))
                services.AddSingleton(new ManagerUpdates(new ImageNotificationChecks(), root, "0.1.0-preview.9"));
            services.AddSingleton<ITalos>(fixture);
            services.AddSingleton<IVmware>(fixture);
        });
        return;
    }
    if (args is ["--check-s3", var port, var ca]) { await S3Checks.Run(root, int.Parse(port), ca); return; }
    if (args is ["--check-terminal-clients"]) { await TerminalChecks.Clients(root); return; }
    if (args is ["--check-machine"]) { await MachineChecks.Run(root); return; }
    if (args is ["--check-autoscaling"]) { await AutoscalingChecks.Run(root); return; }
    if (args is ["--check-access"]) { await AccountChecks.Run(root); return; }
    if (args is ["--check-ova", var imageDir, var imageVersion]) { await ImageChecks.VerifyCache(imageDir, false, imageVersion); return; }
    if (args is ["--check-ova", var cache]) { await ImageChecks.VerifyCache(cache, false); return; }
    if (args is ["--download-ova", var version]) { await ImageChecks.VerifyCache(root, true, version); return; }
    if (args is ["--download-ova"]) { await ImageChecks.VerifyCache(root, true); return; }
    if (args is ["--check-cache"]) { await ArtifactBucketChecks.Run(root); return; }
    if (args is ["--check-sources"]) { await SourceChecks.Run(root); return; }
    AssistantChecks.Run();
    await AssistantChecks.GraniteChecks(root);
    if (args is ["--assistant"])
    {
        AssistantChecks.ReportDevelopmentCoverage();
        return;
    }
    await Toolchain.Current.Prepare(true, false, default);
    if (!Toolchain.Current.Ready) throw new Exception(Toolchain.Current.Problem);
    if (args is ["--check-flux-release"]) { await IntegrationCandidateChecks.CheckRelease(root, "flux"); return; }
    if (args is ["--check-exports"]) { await GitExportChecks.Render(root); return; }
    if (args is ["--check-security-releases"])
    {
        foreach (var app in AddOn.Catalog.Where(x => SecurityApps.IsSecurity(x.Id)))
            await IntegrationCandidateChecks.CheckRelease(root, app.Id);
        return;
    }
    if (args is ["--check-falcon-release"]) { await IntegrationCandidateChecks.CheckRelease(root, "falcon"); return; }
    if (args is ["--check-catalog"]) { await IntegrationCandidateChecks.Run(root, pinned: true); return; }
    if (args is ["--check-integrations"]) { await IntegrationCandidateChecks.Run(root); return; }
    await ArtifactBucketChecks.Run(root);
    await ImageChecks.Run(root);
    await TalosChecks.Run();
    await ToolChecks.Run();
    TerminalChecks.Run();
    OperationLogChecks.Run(root);
    await ImageNotificationChecks.Run(root);
    await OperationsChecks.Run(root);
    await BackupChecks.Run(root);
    await TlsChecks.Run();
    await SetupExportChecks.Run();
    await DirectoryChecks.Run();
    await TaskChecks.Run();
    await VipChecks.Run(root);
    await KeychainChecks.Run();
    await RecoveryChecks.Run(root);
    await NodeChecks.Run(root);
    await ObservationChecks.Run(root);
    IntegrationCandidateChecks.Regression();
    await IntegrationChecks.Run(root);
    await SecurityPostureChecks.Run();
    await SecurityAppChecks.Run(root);
    await RunnerChecks.Run(root);
    await GitOwnershipChecks.Run(root);
    await GitExportChecks.Run();
    await ProfileChecks.Run(root);
    await AccountChecks.Run(root);
    await MachineChecks.Run(root);
    await RolloutChecks.Run(root);
    await MaintenanceChecks.Run(root);
    await AutoscalingChecks.Run(root);
    await ControlPlaneChecks.Run(root);
    await TopologyChecks.Run(root);
    await TalosUpgradeChecks.Run(root);
    foreach (var failure in new[] { "", "folder", "timeout", "absent", "bootstrap", "wait", "shutdown" })
        await Verify(Path.Combine(root, "case-" + failure), failure);
}
finally { Directory.Delete(root, true); }

static void Assert(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static async Task Verify(string path, string failure)
{
    Directory.CreateDirectory(path);
    using var services = new ServiceCollection().AddDbContextFactory<Store>(o => o.UseSqlite("Data Source=" + path + "/test.db")).BuildServiceProvider();
    var factory = services.GetRequiredService<IDbContextFactory<Store>>();
    var fixture = new Fixture { Failure = failure == "shutdown" ? "wait" : failure };
    Vault Keys() => new(DataProtectionProvider.Create(new DirectoryInfo(path + "/keys")));
    Dispatcher Worker() => new(new Scratch(path), factory, Keys(), fixture, fixture, NullLogger<Dispatcher>.Instance);
    var plan = new Plan("demo", "192.0.2.99", new(), Folder: failure == "shutdown" ? null : new("Team"));
    Job Make() => new() { Name = plan.Name, Vip = plan.Vip, Plan = plan, Nodes = Enumerable.Range(1, 5).Select(i => new Node("demo-" + i, i <= 3)).ToArray() };
    await using var db = factory.CreateDbContext();
    await db.Database.EnsureCreatedAsync();
    db.Add(new Admin { Hash = "unused", Credentials = Keys().Seal("vcenter", JsonSerializer.Serialize(new Connection("https://example.invalid", "user", "sensitive-value"))) });
    db.Add(Make());
    await db.SaveChangesAsync();
    db.Add(Make());
    try { await db.SaveChangesAsync(); throw new Exception("Duplicate accepted"); }
    catch (DbUpdateException e) when (e.InnerException is Microsoft.Data.Sqlite.SqliteException { SqliteErrorCode: 19 }) { db.ChangeTracker.Clear(); }

    var worker = Worker();
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var task = worker.Next(stop.Token);
    if (fixture.Failure == "wait")
    {
        while (fixture.Imports == 0) await Task.Delay(10, stop.Token);
        if (failure == "shutdown") stop.Cancel();
        else await worker.Cancel(db, 1);
    }
    await task;
    async Task<Job> Read() => await db.Jobs.AsNoTracking().SingleAsync();
    if (failure == "wait") await Worker().Next(default);
    var state = await Read();
    Assert(!JsonSerializer.Serialize(state).Contains("sensitive-value"), "Leaked secret");
    if (failure != "")
    {
        Assert(state.Status == (failure switch { "wait" => "Cancelled", "shutdown" => "Running", _ => "Paused" }), "Unexpected state " + state.Status);
        fixture.Failure = "";
        async Task Resume()
        {
            if (failure != "shutdown") await db.Jobs.ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, "Queued"));
            await Worker().Next(default);
        }
        await Resume();
        if (failure == "absent")
        {
            Assert((await Read()).Status == "Paused" && fixture.Imports == 1, "Repeated unknown import");
            fixture.Vms.Add("demo-1", "vm-1");
            await Resume();
        }
        if (failure == "bootstrap")
        {
            Assert((await Read()).Status == "Paused" && fixture.Bootstraps == 1, "Repeated bootstrap");
            fixture.Membership = true;
            await Resume();
        }
    }
    var final = await Read();
    Assert(final.Status == "Complete" && fixture.Imports == 5 && fixture.Bootstraps == 1 && fixture.Generations == 1, "Recovery failed " + final.Error);
    Assert(Keys().Open("kubeconfig-1", final.Kubeconfig!) == "sensitive-value" && (failure == "folder" ? state.Secrets == null : state.Secrets == final.Secrets), "Lost protected artifact");
    if (failure != "shutdown")
        Assert(fixture.CreatedFolders == 1 && final.Plan.Folder?.Id == "child", "Lost or repeated folder creation");
    if (failure == "")
    {
        var tools = new MonitorTools();
        var monitor = new ClusterMonitor(factory, new Scratch(path), tools, Keys());
        var samples = await Task.WhenAll(monitor.Read(1, default), monitor.Read(1, default));
        Assert(tools.Requests == 3 && samples.All(s => s?.Usage is { Cpu: 2.5, Memory: 5 } && s.Ready == 4 && s.NodeStatus(final.Nodes[4]) == "Not ready"), "Readiness or shared probe failed");
        var ready = await monitor.Probe(plan.Vip, "sensitive-value", final.Nodes, default);
        Assert(ready.Ready == 5 && (ready with { Checked = DateTime.UtcNow.AddMinutes(-1) }).NodeStatus(final.Nodes[0]) == "Stale", "Stale readiness");
        tools.Unavailable = true;
        var failed = await monitor.Probe(plan.Vip, "sensitive-value", final.Nodes, default);
        Assert(failed.Reported == null && failed.NodeStatus(final.Nodes[0]) == "Unknown" &&
            !JsonSerializer.Serialize(failed).Contains("sensitive-value") && !Directory.EnumerateDirectories(path, "talos-job-*").Any(), "Probe failure leaked data");
        Console.WriteLine("PASS live readiness, shared queries, stale state, failure redaction and cleanup");
        fixture.Failure = "destroy";
        await db.Jobs.ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, "Teardown queued"));
        await Worker().Next(default);
        var paused = await Read();
        Assert(paused.Status == "Teardown paused" && paused.Nodes.Count(n => n.Removing) == 1 &&
            fixture.Vms.Count == 4 && !paused.Error!.Contains("sensitive-value"), "Ambiguous deletion did not pause");
        fixture.Failure = "";
        await db.Jobs.ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, "Destroying"));
        await Worker().Next(default);
        Assert((await Read()).Status == "Teardown paused" && fixture.Vms.Count == 4, "Restart repeated teardown");
        await db.Jobs.ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, "Teardown queued"));
        await Worker().Next(default);
        var destroyed = await Read();
        Assert(destroyed.Status == "Destroyed" && destroyed.Nodes.All(n => n.Removed) && fixture.Vms.Count == 0 &&
            destroyed.Secrets == null && destroyed.Generated == null && destroyed.Kubeconfig == null && destroyed.Talosconfig == null,
            "Incomplete teardown");
        db.Add(Make());
        await db.SaveChangesAsync();
        Console.WriteLine("PASS teardown interruption, reconciliation, credential cleanup and reservation release");
    }
    Console.WriteLine("PASS duplicate prevention, redaction and recovery: " + (failure == "" ? "success" : failure));
}
