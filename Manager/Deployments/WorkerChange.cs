namespace Manager;

public record WorkerScale(string? Group, int Count, WorkerGroup? Definition = null);

public record WorkerChange(Node? New, Guid? OfflineVm = null, Node[]? Remaining = null,
    int Completed = 0, WorkerGroup? Definition = null)
{
    internal static WorkerChange? Create(Job job, MaintenanceAction action, string? vm, WorkerScale? scale = null)
    {
        if (action is not (MaintenanceAction.AddWorker or MaintenanceAction.RemoveWorker or MaintenanceAction.ReplaceWorker))
            return null;
        var old = vm == null ? null : job.Nodes.Single(n => n.Name == vm);
        if (old != null && (old.Control || job.Plan.Group(old)?.SeparateHosts == true))
            throw new SafeError("Select a worker outside host separation rules. Control-plane changes require separate etcd recovery.");
        if (action == MaintenanceAction.RemoveWorker)
        {
            Desired(job.Plan, old, null);
            return new(New: null);
        }
        scale ??= new(old?.Group, 1);
        if (action != MaintenanceAction.AddWorker && scale != new WorkerScale(old?.Group, 1))
            throw new SafeError("Replacement must preserve the original worker group.");
        if (job.Secrets == null || scale.Count is < 1 or > 24 || job.Nodes.Length + scale.Count > 25)
            throw new SafeError("Adding or replacing requires saved cluster secrets and space for the requested workers within the 25 VM limit.");
        var existing = job.Plan.Groups?.SingleOrDefault(g => g.Name == scale.Group);
        if (scale.Definition is { } definition)
        {
            if (existing != null || definition.Name != scale.Group || definition.Count != scale.Count || definition.SeparateHosts)
                throw new SafeError("Choose a new, unique group without host separation.");
        }
        else if (scale.Group != null && (existing == null || existing.SeparateHosts))
            throw new SafeError("Select a recorded worker group without host separation.");
        // Preserve the cluster's random prefix for vCenter discovery. Check
        // for stale VMs under the proposed name before importing.
        var first = job.Nodes.First(n => n.Control).Name;
        var index = first.LastIndexOf("-cp", StringComparison.Ordinal);
        var prefix = index >= 0 ? first[..index] : job.Name + "-" + Guid.NewGuid().ToString("N")[..8];
        if (scale.Group != null) prefix += "-" + scale.Group;
        var occupied = job.Nodes.Select(n => n.Name).ToHashSet();
        var additions = Enumerable.Range(1, 99).Select(i => $"{prefix}-w{i}")
            .Where(name => !occupied.Contains(name)).Take(scale.Count)
            .Select(name => new Node(name, false, Group: scale.Group)).ToArray();
        var desired = job.Plan;
        foreach (var node in additions)
            desired = Desired(desired, old, node, node == additions[0] ? scale.Definition : null);
        return new(additions[0], Remaining: additions[1..], Definition: scale.Definition);
    }

    internal static Plan Desired(Plan plan, Node? old, Node? added, WorkerGroup? definition = null)
    {
        if (old == null && definition != null)
            plan = plan with { Groups = [.. plan.Groups ?? [], definition with { Count = 1 }] };
        else if (old == null && added?.Group is string name)
        {
            if (plan.Group(added) is not { SeparateHosts: false })
                throw new SafeError("Cannot resize this worker group.");
            plan = plan with { Groups = plan.Groups!.Select(g => g.Name == name ? g with { Count = g.Count + 1 } : g).ToArray() };
        }
        else if (old == null)
            plan = plan with { WorkerCount = plan.WorkerCount + 1 };
        else if (added == null && old.Group == null)
            plan = plan with { WorkerCount = plan.WorkerCount - 1 };
        else if (added == null)
            plan = plan with
            {
                Groups = plan.Groups!.Select(g => g.Name == old.Group ? g with { Count = g.Count - 1 } : g)
                    .Where(g => g.Count > 0).ToArray()
            };
        Topology.Validate(plan);
        return plan;
    }
}

public sealed partial class Dispatcher
{
    private async Task<Plan> ChangeWorkers(Store db, Job job, Connection connection, string dir, CancellationToken ct)
    {
        while (true)
        {
            var current = job.Plan.Maintenance!;
            var verified = await ChangeOneWorker(db, job, connection, dir, ct);
            if (current.Worker is not { Remaining: { Length: > 0 } remaining } batch) return verified;

            // Commit membership and advance the cursor together. After a restart only
            // the next VM can be imported, even if its preflight has not started.
            var next = new WorkerChange(remaining[0], Remaining: remaining[1..], Completed: batch.Completed + 1);
            job.Plan = verified with { Maintenance = current with { Phase = MaintenancePhase.Review, Worker = next } };
            job.Record(job.Step);
            job.Step = "Checking remaining capacity · " + job.Plan.Maintenance!.Description;
            Audit.Step(db, job, "workers", $"Verified worker {next.Completed} · {batch.New!.Name}");
            await db.SaveChangesAsync(ct);
        }
    }

    private async Task<Plan> ChangeOneWorker(Store db, Job job, Connection connection, string dir, CancellationToken ct)
    {
        var plan = job.Plan;
        var intent = plan.Maintenance!;
        var change = intent.Worker!;
        var original = job.Nodes;
        var old = intent.Vm == null ? null : original.Single(n => n.Name == intent.Vm);
        if (old?.Control == true || change.New?.Control == true || old != null && plan.Group(old)?.SeparateHosts == true)
            throw new SafeError("Cannot change this machine through worker maintenance.");
        var desired = WorkerChange.Desired(plan, old, change.New, change.Definition);
        // Include a new group during placement checks, but keep a retiring group's
        // definition available until the old VM is confirmed absent.
        var inventoryPlan = old == null ? desired : plan;
        var location = inventoryPlan.Target();

        async Task Save(MaintenancePhase phase, string message)
        {
            ct.ThrowIfCancellationRequested();
            intent = intent with { Phase = phase, Worker = change };
            job.Plan = plan with { Maintenance = intent };
            job.Step = message;
            job.Record(message);
            Audit.Step(db, job, "workers", $"{intent.Action} · {phase}");
            await db.SaveChangesAsync(ct);
        }

        async Task<Guid?> Offline()
        {
            if (old == null) return null;
            if (vm is not IWorkerIdentity source) throw new SafeError("Worker power verification is unavailable.");
            var uuid = await source.OfflineUuid(connection, plan, old, ct);
            if (uuid != null && intent.Action != MaintenanceAction.ReplaceWorker)
                throw new SafeError("Scale-down requires a live worker. Use replacement to recover a powered-off VM.");
            return uuid;
        }

        async Task<Node[]> Refresh(Node[] expected)
        {
            // Keep the committed membership unchanged until the final check.
            var snapshot = new Job { Name = job.Name, Vip = job.Vip, Plan = inventoryPlan, Nodes = expected };
            return await UpgradeNodes(snapshot, connection, ct);
        }

        async Task<MaintenanceNode?> Verify(Node[] expected)
        {
            if (change.OfflineVm != await Offline())
                throw new SafeError("The worker power state changed. Verify fencing before recovery.");
            var offline = change.OfflineVm is Guid id ? new OfflineWorker(old!.Name, id) : null;
            var live = await Refresh(expected.Where(n => n.Name != offline?.Name).ToArray());
            Node[] all = offline == null ? live : [.. live, old!];
            var report = await MaintenanceTool.Inspect(dir, inventoryPlan, all, ct, offline);
            if (report.Server != plan.KubernetesVersion || report.Nodes.Any(n => n.Kubelet != plan.KubernetesVersion ||
                n.Cordoned && n.Vm != old?.Name))
                throw new SafeError("Resolve Kubernetes version drift and scheduling on the other nodes.");
            if (old == null) return null;
            var victim = report.Nodes.Single(n => n.Vm == old.Name);
            if (intent.Identity != null && (intent.Identity != victim.Identity || intent.Boot != victim.Boot))
                throw new SafeError("Target node UID or boot changed. Verify worker ownership before continuing.");
            if (offline == null)
            {
                var current = live.Single(n => n.Name == old.Name);
                if (await RollbackTool.Boot(dir, current, live, ct) != victim.Boot)
                    throw new SafeError("Kubernetes and Talos disagree on the running worker identity.");
            }
            else if (!await MaintenanceTool.Drained(dir, plan, victim.Identity, ct))
                throw new SafeError("Regular pods remain on the offline worker. Verify fencing, storage and pod recovery before replacement.");
            return victim;
        }

        if (intent.Phase == MaintenancePhase.Review)
        {
            change = change with { OfflineVm = await Offline() };
            var victim = await Verify(original);
            if (victim != null)
            {
                if (!await vm.CheckDestroy(connection, location, old!, ct))
                    throw new SafeError("The recorded worker VM was not found.");
                intent = intent with { Identity = victim.Identity, Boot = victim.Boot };
            }
            if (change.New is { } candidate)
            {
                await vm.Preflight(connection, location, [candidate, .. change.Remaining ?? []], ct);
                // Generate from the original secrets at the current releases.
                // An old deployment's sealed YAML can reference pre-upgrade versions.
                var staging = Directory.CreateDirectory(Path.Combine(dir, "worker")).FullName;
                await talos.Generate(staging, desired, vault.Open($"job-{job.Id}", job.Secrets!), ct);
                var file = candidate.Group == null ? "worker.yaml" : $"group-{candidate.Group}.yaml";
                var yaml = await File.ReadAllTextAsync(Path.Combine(staging, file), ct);
                Directory.Delete(staging, true);
                StoreGenerated(job, candidate.Name + ".yaml", yaml);
                await Save(MaintenancePhase.Review, ImageFactory.Step);
                using var imageLease = (talos as TalosEngine)?.Artifacts?.UseImages();
                var ova = await talos.Image(ct, plan.TalosVersion);
                await Save(MaintenancePhase.Importing, "Importing new worker · " + candidate.Name);
                var id = await vm.Import(connection, location, candidate, ova, ct);
                change = change with { New = candidate with { Id = id } };
                await Save(MaintenancePhase.Configuring, $"Imported {candidate.Name} · {id}");
            }
            else await Save(MaintenancePhase.Draining, "Preparing to drain · " + old!.Name);
        }

        if (intent.Phase == MaintenancePhase.Importing)
        {
            var pending = change.New!;
            var id = await vm.Find(connection, location, pending, ct)
                ?? throw new SafeError($"Import of {pending.Name} remains unresolved. Verify the vCenter task.");
            change = change with { New = pending with { Id = id } };
            await Save(MaintenancePhase.Configuring, $"Recovered {pending.Name} · {id}");
        }
        if (intent.Phase == MaintenancePhase.Configuring)
        {
            var pending = change.New!;
            if (original.Any(n => n.Id == pending.Id))
                throw new SafeError("New VM ID overlaps the original membership.");
            var disk = await vm.Configure(connection, location, pending, LoadGenerated(job)[pending.Name + ".yaml"], ct);
            change = change with { New = pending with { DiskIdentity = disk } };
            await Save(MaintenancePhase.Joining, "Starting worker and waiting for DHCP · " + pending.Name);
        }
        if (intent.Phase == MaintenancePhase.Joining)
        {
            var pending = change.New!;
            await vm.PowerOn(connection, location, pending, ct);
            var ip = await vm.Address(connection, location, pending, ct);
            if (original.Any(n => n.Ip == ip) || ip == plan.Vip || ip == plan.GatewayVip || ip == plan.F5Vip)
                throw new SafeError("A new worker address overlaps a recorded lease or VIP. Check DHCP.");
            change = change with { New = pending with { Ip = ip } };
            await Save(MaintenancePhase.Joining, "Waiting for Talos and Kubernetes to register · " + pending.Name);
            await talos.WaitForApi(dir, ip, ct);
            for (int attempt = 0; ; attempt++)
            {
                try { await Verify([.. original, change.New!]); break; }
                catch (SafeError) when (attempt < 20) { await Task.Delay(TimeSpan.FromSeconds(10), ct); }
            }
            var live = await Refresh([.. original.Where(n => n.Name != old?.Name), change.New!]);
            var added = live.Single(n => n.Name == pending.Name);
            if (await Upgrader.Version(dir, added, live, ct) != plan.TalosVersion)
                throw new SafeError("The new worker is running a different Talos release.");
            change = change with { New = added };
            await Save(old == null ? MaintenancePhase.Verifying : MaintenancePhase.Draining, $"Joined {added.Name} · {added.Id} · {added.Ip}");
        }
        if (intent.Phase == MaintenancePhase.Draining)
        {
            Node[] expected = change.New == null ? original : [.. original, change.New];
            var current = (await Verify(expected))!;
            if (change.OfflineVm == null)
            {
                if (!current.Cordoned || !await MaintenanceTool.Drained(dir, plan, current.Identity, ct))
                {
                    await Save(MaintenancePhase.Draining, "Draining · " + old!.Name);
                    await RollbackTool.Drain(dir, plan, current.Identity, ct);
                }
                current = (await Verify(expected))!;
                if (!current.Cordoned || !await MaintenanceTool.Drained(dir, plan, current.Identity, ct))
                    throw new SafeError("Verify cordon and workload eviction before removing the worker.");
            }
            await Save(MaintenancePhase.DeletingVm, $"Deleting {old!.Name} and its disk · {old.Id}");
            if (await Offline() != change.OfflineVm) throw new SafeError("Worker power state changed.");
            await vm.Destroy(connection, location, old, ct);
        }
        if (intent.Phase == MaintenancePhase.DeletingVm)
        {
            if (await vm.CheckDestroy(connection, location, old!, ct))
                throw new SafeError("The original VM remains visible. Inspect Recent Tasks and verify removal manually.");
            if (await MaintenanceTool.NodeExists(dir, plan, intent.Identity!, ct))
            {
                await Save(MaintenancePhase.DeletingNode, "Removing Kubernetes node · " + intent.Identity!.Name);
                await MaintenanceTool.DeleteNode(dir, plan, intent.Identity, ct);
            }
            else await Save(MaintenancePhase.Verifying, "Original VM and node absent");
        }
        if (intent.Phase == MaintenancePhase.DeletingNode)
        {
            if (await MaintenanceTool.NodeExists(dir, plan, intent.Identity!, ct))
                throw new SafeError("The old Kubernetes node remains. Check its UID and deletion status.");
            await Save(MaintenancePhase.Verifying, "Original VM and node removed");
        }
        if (intent.Phase != MaintenancePhase.Verifying)
            throw new SafeError("Unknown worker checkpoint.");
        Node[] members = original.Where(n => n.Name != old?.Name).ToArray();
        if (change.New != null) members = [.. members, change.New];
        var final = await Refresh(members);
        await Upgrader.Healthy(dir, desired, final, ct);
        if (old != null && job.Generated != null)
            StoreGenerated(job, old.Name + ".yaml", null);
        job.Nodes = final;
        job.Step = $"Verified {desired.TotalWorkers} {(desired.TotalWorkers == 1 ? "worker" : "workers")} · {intent.Description}";
        return desired;
    }
}
