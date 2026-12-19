using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace Manager;

// A process lock on the data directory guarantees a single executor.
// Write intent before issuing non-repeatable calls, including after a restart.
public sealed partial class Dispatcher(Scratch scratch, IDbContextFactory<Store> factory, Vault vault, IVmware vm, ITalos talos,
    ILogger<Dispatcher> logger, OperationLog? log = null) : BackgroundService
{
    readonly object gate = new();
    (int Id, CancellationTokenSource Source)? active;

    public async Task Cancel(Store db, int id, string actor = "system:dispatcher", Func<Task>? authorize = null)
    {
        await using var tx = await db.Database.BeginTransactionAsync();
        if (authorize != null) await authorize();
        var count = await db.Jobs.Where(j => j.Id == id && (j.Status == "Queued" || j.Status == "Running"))
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, "Cancelling").SetProperty(j => j.Updated, DateTime.UtcNow));
        if (count == 0)
            count = await db.Jobs.Where(j => j.Id == id && (j.Status == "Teardown queued" || j.Status == "Destroying"))
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, "Stopping teardown").SetProperty(j => j.Updated, DateTime.UtcNow));
        if (count == 0)
            count = await db.Jobs.Where(j => j.Id == id && (j.Status == "Upgrade queued" || j.Status == "Upgrading"))
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, "Stopping upgrade").SetProperty(j => j.Updated, DateTime.UtcNow));
        if (count == 0)
            count = await db.Jobs.Where(j => j.Id == id && (j.Status == "Rollback queued" || j.Status == "Rolling back"))
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.Status, "Stopping rollback").SetProperty(j => j.Updated, DateTime.UtcNow));
        if (count == 0) throw new SafeError("Deployment is no longer running.");
        await Audit.Write(db, actor, "Approval", "Stop operation", id);
        await tx.CommitAsync();
        lock (gate) if (active is { } run && run.Id == id) run.Source.Cancel();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var unavailable = false;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var ran = await Next(stoppingToken);
                if (unavailable) log?.Write(LogLevel.Information, "Deployments", "Deployment queue recovered.");
                unavailable = false;
                if (ran) continue;
            }
            catch (Exception e) when (!stoppingToken.IsCancellationRequested)
            {
                if (!unavailable)
                {
                    const string warning = "Deployment queue unavailable. Check database access and disk space. Retrying.";
                    if (log == null) logger.LogError(warning);
                    else log.Write(LogLevel.Error, "Deployments", warning + " " + OperationLog.Reason(e));
                    unavailable = true;
                }
            }
            await Task.Delay(2000, stoppingToken);
        }
    }

    public async Task<bool> Next(CancellationToken stop)
    {
        await using var db = await factory.CreateDbContextAsync(stop);
        using var run = CancellationTokenSource.CreateLinkedTokenSource(stop);
        var queued = await db.Jobs.AsNoTracking().Where(j => j.Status == "Maintenance queued" || j.Status == "Upgrade queued")
            .Select(j => new { j.Id, j.Intent }).ToArrayAsync(stop);
        var later = queued.Where(j => JsonSerializer.Deserialize<Plan>(j.Intent)?.Window?.Start > DateTime.UtcNow)
            .Select(j => j.Id).ToArray();
        var job = await db.Jobs.Where(j => !later.Contains(j.Id) || j.Status.StartsWith("Stopping"))
            .Where(j => j.Status == "Queued" || j.Status == "Running" || j.Status == "Cancelling" ||
                j.Status == "Maintenance queued" || j.Status == "Maintaining" || j.Status == "Stopping maintenance" ||
                j.Status == "Upgrade queued" || j.Status == "Upgrading" || j.Status == "Stopping upgrade" ||
                j.Status == "Rollback queued" || j.Status == "Rolling back" || j.Status == "Stopping rollback" ||
                j.Status == "Teardown queued" || j.Status == "Destroying" || j.Status == "Stopping teardown")
            .OrderByDescending(j => j.Status == "Cancelling").ThenBy(j => j.Id).FirstOrDefaultAsync(stop);
        if (job == null) return false;
        if (job.Status == "Cancelling")
        {
            job.Status = "Cancelled";
            job.Record("Cancelled. Retain listed VMs and check vCenter for pending tasks." + Recovery(job));
            await db.SaveChangesAsync();
            log?.Write(LogLevel.Information, "Deployments", $"Job {job.Id} cancelled. Check vCenter for pending tasks.");
            return true;
        }

        var maintenance = job.Status is "Maintenance queued" or "Maintaining" or "Stopping maintenance";
        var rollback = job.Status is "Rollback queued" or "Rolling back" or "Stopping rollback";
        var upgrade = rollback || job.Status is "Upgrade queued" or "Upgrading" or "Stopping upgrade";
        var teardown = job.Status is "Teardown queued" or "Destroying" or "Stopping teardown";
        var operation = maintenance ? "Maintenance" : rollback ? "Rollback" : upgrade ? "Upgrade" : teardown ? "Teardown" : "Deployment";
        var reference = log?.Write(LogLevel.Information, "Deployments", $"Job {job.Id} · {operation} worker started.");
        // Journal entries include VM names, folder paths and addresses. Publish fixed phase names instead.
        var phase = operation;
        void Enter(string name)
        {
            phase = name;
            log?.Write(LogLevel.Debug, "Deployments", $"Job {job.Id} · {name}.", reference);
        }
        lock (gate) active = (job.Id, run);
        try
        {
            if (job.Status is "Maintenance queued" or "Upgrade queued" && job.Plan.Window is { } window)
            {
                if (window.Start > DateTime.UtcNow) return false;
                if (window.End <= DateTime.UtcNow) throw new SafeError("Maintenance window expired. Review and reschedule.");
                job.Plan = job.Plan with { Window = null };
            }
            if (maintenance)
            {
                await Maintain(db, job, run.Token);
                log?.Write(LogLevel.Information, "Deployments", $"Job {job.Id} · {operation} completed.", reference);
                return true;
            }
            if (upgrade)
            {
                await Rollout(db, job, run.Token);
                log?.Write(LogLevel.Information, "Deployments", $"Job {job.Id} · {operation} completed.", reference);
                return true;
            }
            if (teardown)
            {
                await Teardown(db, job, run.Token);
                log?.Write(LogLevel.Information, "Deployments", $"Job {job.Id} · {operation} completed.", reference);
                return true;
            }
            if (job.Status == "Running" && job.Plan.NewPool is { Creating: true })
                throw new SafeError("The worker stopped during resource pool creation.");
            job.Status = "Running";
            job.Record(job.History.Length > 0
                ? "Rechecking deployment after " + job.Step
                : "Started reconciliation");
            await db.SaveChangesAsync(stop);
            await Execute(db, job, run.Token, Enter);
            job.Status = "Complete";
            job.Record("Passed · " + job.Step);
            job.Step = "Cluster ready";
            job.Record(job.Step);
            await db.SaveChangesAsync();
            log?.Write(LogLevel.Information, "Deployments", $"Job {job.Id} · Cluster readiness verified.", reference);
        }
        catch (DbUpdateConcurrencyException) { /* Durable cancellation takes precedence. */ }
        catch (OperationCanceledException) when (run.IsCancellationRequested) { /* Recover from journal. */ }
        catch (Exception e)
        {
            job.Status = maintenance ? "Maintenance paused" : rollback ? "Rollback paused" : upgrade ? "Upgrade paused" : teardown ? "Teardown paused" : "Paused";
            var reason = e is SafeError ? e.Message : "Step failed. Check tool installation, connectivity and remote task state before retrying.";
            job.Error = reason + (maintenance ? MaintenanceRecovery(job) : upgrade ? UpgradeRecovery(job) : teardown ? " Check the VM list and Recent Tasks before confirming teardown again." : Recovery(job));
            if (log != null)
            {
                var advice = phase is "vCenter placement and inventory" or "VM import and configuration" or "VM power on"
                    ? VCenterTls.Advice(e) : e is SafeError ? "Review the current step and recovery instructions before retrying." : OperationLog.Reason(e);
                log.Write(LogLevel.Warning, "Deployments", $"Job {job.Id} paused during {phase}. {advice}", reference);
                job.Error += $" Reference {reference}.";
            }
            job.Record("Paused during " + job.Step + " · " + job.Error);
            await db.SaveChangesAsync();
        }
        finally { lock (gate) active = null; }
        return true;
    }

    static string Recovery(Job job) => job.Plan.NewPool is { Creating: true } pool
        ? $" Inspect Recent Tasks. Retry only after verifying an empty pool named {pool.Name} under {pool.Parent}. Retry reuses it and never repeats creation."
        : job.Importing != null
        ? $" Inspect import of {job.Importing} in vCenter. Retry only adopts a verified matching VM."
        : job.BootstrapStarted && !job.BootstrapConfirmed
            ? " Inspect etcd on the first control plane. Retry checks membership without repeating bootstrap." : "";

    async Task Execute(Store db, Job job, CancellationToken ct, Action<string> enter)
    {
        enter("vCenter placement and inventory");
        var connection = vault.Read(await db.Admins.SingleAsync(ct), job.Plan.VCenter);
        var plan = job.Plan;
        Vmware.VerifyParent(plan.Placement);
        var nodes = job.Nodes;
        string? previous = null;
        async Task Checkpoint(string step)
        {
            ct.ThrowIfCancellationRequested();
            if (previous != null) job.Record("Passed · " + previous);
            job.Step = previous = step;
            Audit.Step(db, job, "deployment", step);
            job.Nodes = nodes;
            await db.SaveChangesAsync(ct);
        }

        plan = await ResolvePool(connection, job, Checkpoint, ct);
        if (plan.Folder is { } folder)
        {
            await Checkpoint("Checking VM folder · " + folder.Name);
            var current = await vm.Folder(connection, plan.Placement, folder.Name, ct);
            if (folder.Id != null && current.Id != folder.Id)
                throw new SafeError("Restore the original VM folder under its selected parent before retrying.");
            if (current.Occupied && !folder.Occupied && nodes.All(n => n.Id == null) && job.Importing == null)
                throw new SafeError("The VM folder became non-empty after review. Check its contents and clear the conflict before retrying.");
            if (current.Id == null)
            {
                if (folder.Creating)
                    throw new SafeError("Folder creation outcome is unknown. Check vCenter and ensure an empty folder with the requested name exists under the selected parent before retrying.");
                await Checkpoint("Validating parent placement and capacity");
                await vm.Preflight(connection, plan, nodes, ct);
                job.Plan = plan with { Folder = folder with { Creating = true } };
                await Checkpoint("Creating VM folder · " + folder.Name);
                await vm.CreateFolder(connection, plan.Placement, folder.Name, ct);
                current = await vm.Folder(connection, plan.Placement, folder.Name, ct);
                if (current.Id == null || current.Occupied)
                    throw new SafeError("Verify the new VM folder is present and empty before retrying.");
                folder = folder with { CreatedByManager = true };
            }
            job.Plan = plan with { Folder = folder with { Id = current.Id, Creating = false } };
            plan = job.Plan.Target();
        }

        await Checkpoint("Checking VM identities");
        for (int i = 0; i < nodes.Length; i++)
        {
            var node = nodes[i];
            var found = await vm.Find(connection, plan, node, ct);
            if (node.Id != null && node.Id != found)
                throw new SafeError($"Restore or verify the original {node.Name} ({node.Id}) in vCenter.");
            if (job.Importing == node.Name)
            {
                if (found == null) throw new SafeError("Previous import outcome is unknown.");
                nodes[i] = node with { Id = found };
                job.Importing = null;
                await Checkpoint("Recovered " + node.Name);
            }
            else if (found != null && node.Id == null) throw new SafeError($"Unexpected VM {node.Name}. Resolve the name collision in vCenter.");
        }

        await Checkpoint("Validating placement, permissions and capacity");
        await vm.Preflight(connection, plan, nodes, ct);
        enter("Talos configuration generation");
        await Checkpoint("Generating and validating Talos configuration");
        var dir = Directory.CreateDirectory(Path.Combine(scratch.Root, "talos-job-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            string purpose = $"job-{job.Id}";
            if (job.Secrets == null)
            {
                job.Secrets = vault.Seal(purpose, await talos.Secrets(dir, ct, plan.TalosVersion));
                await db.SaveChangesAsync(ct);
            }
            string[] files = ["controlplane.yaml", "worker.yaml", "talosconfig", .. (plan.Groups ?? []).Select(g => $"group-{g.Name}.yaml")];
            if (job.Generated == null)
            {
                await talos.Generate(dir, plan, vault.Open(purpose, job.Secrets), ct);
                var configs = files.ToDictionary(f => f, f => File.ReadAllText(Path.Combine(dir, f)));
                job.Generated = vault.Seal(purpose, JsonSerializer.Serialize(configs));
                await db.SaveChangesAsync(ct);
            }
            var saved = JsonSerializer.Deserialize<Dictionary<string, string>>(vault.Open(purpose, job.Generated))!;
            // Keep only the client credential on disk while waiting for vCenter and Talos.
            foreach (var file in files.Append("secrets.yaml"))
                File.Delete(Path.Combine(dir, file));
            await File.WriteAllTextAsync(Path.Combine(dir, "talosconfig"), saved["talosconfig"], ct);
            CiliumBootstrap? cilium = null;
            if (plan.CiliumVersion != null)
            {
                Release.Validate(plan);
                cilium = (talos as TalosEngine)?.Cilium(dir) ?? throw new SafeError("Cilium bootstrap is unavailable.");
                if (plan.CiliumInstall == null)
                {
                    enter("Cilium chart verification");
                    await Checkpoint("Verifying Cilium chart and Hubble settings");
                    await cilium.Prepare(plan, ct);
                }
            }
            using var imageLease = (talos as TalosEngine)?.Artifacts?.UseImages();
            string? ova = null;
            if (nodes.Any(n => n.Id == null))
            {
                enter("Image acquisition and verification");
                await Checkpoint(ImageFactory.Step);
                ova = await talos.Image(ct, plan.TalosVersion);
                if (job.Plan.Folder is { } target)
                {
                    var current = await vm.Folder(connection, job.Plan.Placement, target.Name, ct);
                    if (current.Id != target.Id || (current.Occupied && !target.Occupied && nodes.All(n => n.Id == null)))
                        throw new SafeError("VM folder changed since review. Verify its identity and contents before retrying.");
                }
            }
            enter("VM import and configuration");
            for (int i = 0; i < nodes.Length; i++)
            {
                var node = nodes[i];
                if (node.Id == null)
                {
                    job.Importing = node.Name;
                    await Checkpoint("Importing " + node.Name);
                    var id = await vm.Import(connection, plan, node, ova!, ct);
                    nodes[i] = node = node with { Id = id };
                    job.Importing = null;
                }
                await Checkpoint("Checking hardware and guestinfo · " + node.Name);
                var disk = await vm.Configure(connection, plan, node, saved[node.Control ? "controlplane.yaml" : node.Group == null ? "worker.yaml" : $"group-{node.Group}.yaml"], ct);
                nodes[i] = node = node with { DiskIdentity = disk };
            }
            await SeparateHosts(connection, job, plan, nodes, Checkpoint, ct);
            enter("VM power on");
            foreach (var node in nodes)
            {
                await Checkpoint("Checking power · " + node.Name);
                await vm.PowerOn(connection, plan, node, ct);
            }
            enter("DHCP discovery");
            for (int i = 0; i < nodes.Length; i++)
            {
                var node = nodes[i];
                await Checkpoint("Waiting for DHCP · " + node.Name);
                var ip = await vm.Address(connection, plan, node, ct);
                if (ip == plan.Vip || ip == plan.GatewayVip || ip == plan.F5Vip || nodes.Take(i).Any(n => n.Ip == ip))
                    throw new SafeError("Duplicate guest IP or VIP detected. Verify DHCP leases and the reserved address.");
                nodes[i] = node with { Ip = ip };
            }
            var first = nodes[0].Ip!;
            job.Talosconfig = vault.Seal("talosconfig-" + job.Id, saved["talosconfig"]);
            enter("Talos API authentication");
            await Checkpoint("Authenticating Talos API · " + first);
            await talos.WaitForApi(dir, first, ct);
            enter("etcd bootstrap and reconciliation");
            if (!job.BootstrapStarted)
            {
                job.BootstrapStarted = true;
                await Checkpoint("Bootstrapping etcd · " + first);
                await talos.Bootstrap(dir, first, ct);
            }
            else if (!await talos.Bootstrapped(dir, first, ct))
                throw new SafeError("Cannot confirm etcd membership. Verify quorum and the first node before retrying.");
            job.BootstrapConfirmed = true;
            if (cilium != null)
            {
                enter("Cilium network bootstrap");
                await Checkpoint("Waiting for the Kubernetes API before installing networking");
                await cilium.WaitForApi(first, ct);
                job.Kubeconfig = vault.Seal("kubeconfig-" + job.Id, await File.ReadAllTextAsync(Path.Combine(dir, "kubeconfig"), ct));
                await Checkpoint("Checking Cilium installation state");
                await cilium.Install(plan, async intent =>
                {
                    job.Plan = job.Plan with { CiliumInstall = intent };
                    await Checkpoint("Installing Cilium and Hubble Relay");
                }, ct);
            }
            enter("Cluster readiness checks");
            await Checkpoint("Checking Talos, etcd, Kubernetes API and all expected nodes");
            await talos.Ready(dir, plan, nodes, ct);
            job.Kubeconfig = vault.Seal("kubeconfig-" + job.Id, await File.ReadAllTextAsync(Path.Combine(dir, "kubeconfig"), ct));
            job.Talosconfig = vault.Seal("talosconfig-" + job.Id, await File.ReadAllTextAsync(Path.Combine(dir, "talosconfig"), ct));
        }
        finally { Directory.Delete(dir, true); }
    }
}

public record Scratch(string Root);
