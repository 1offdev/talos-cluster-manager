namespace Manager.Components;

public partial class ClusterForm
{
    private EnvironmentProfile[] profiles = [];
    private string profile = "", profileName = "", childPool = "";
    private string? profileMessage;
    private bool acceptPool;
    private Placement Selection => new(dc, compute, pool, store, network, folder);
    private bool PlacementReady => inventory != null && pool != "" && store != "" && network != "" && folder != "";
    private EnvironmentProfile? ActiveProfile => profiles.FirstOrDefault(p => p.Name == profile);

    private Task ApplyProfile() => ApplyDefaults(ActiveProfile);

    private async Task ApplyDefaults(EnvironmentProfile? selected)
    {
        profileMessage = null;
        childPool = "";
        profileName = "";
        groups.Clear();
        preset = "Standard";
        Preset();
        acceptOverrides = false;
        if (selected?.Layout is { } t)
        {
            (controlCount, workerCount, schedule, separate) = (t.Controls, t.Workers, t.Schedule, t.Separate);
            preset = (controlCount, workerCount, schedule) switch
            {
                (3, 2, false) => "Standard",
                (1, 0, true) => "Sandbox",
                (1, 1, false) => "Development",
                (3, 0, true) => "Compact",
                _ => "Custom"
            };
            groups.AddRange(t.Groups.Select(g => new GroupInput
            {
                Name = g.Name,
                Count = g.Count,
                Cpu = g.Cpu,
                Ram = g.Ram,
                Disk = g.Disk,
                Labels = g.Labels ?? "",
                Taints = g.Taints ?? "",
                Separate = g.SeparateHosts,
                Pool = g.Pool ?? "",
                Datastore = g.Datastore ?? "",
                Network = g.Network ?? "",
                Folder = g.Folder ?? ""
            }));
        }
        if (selected is { } saved)
        {
            (dc, compute, pool, store, network, folder) = saved.Placement;
            (cpCpu, cpRam, workerCpu, workerRam, disk) = (saved.ControlCpu, saved.ControlRam, saved.WorkerCpu, saved.WorkerRam, saved.Disk);
        }
        else
        {
            dc = compute = pool = store = network = folder = "";
            (cpCpu, cpRam, workerCpu, workerRam, disk) = (2, 4, 4, 8, 50);
        }
        await Refresh();
    }

    private async Task SaveProfile(bool update)
    {
        if (busy != null || !PlacementReady) return;
        var previous = update ? ActiveProfile : null;
        if (update && previous == null) return;
        busy = "Saving profile…";
        profileMessage = error = null;
        try
        {
            var saved = new EnvironmentProfile(previous?.Name ?? profileName.Trim(), Selection, cpCpu, cpRam, workerCpu, workerRam, disk,
                new(controlCount, workerCount, schedule, separate && controlCount > 1, groups.Select(g => g.ToGroup()).ToArray()));
            await Service.SaveProfile(saved, previous);
            profiles = await Service.ListProfiles();
            profile = saved.Name;
            profileName = "";
            profileMessage = $"Saved placement and sizing for {profile}.";
        }
        catch (Exception ex)
        {
            error = ex is SafeError ? ex.Message : "Could not save profile. Refresh inventory and check the profile list.";
        }
        finally { busy = null; }
    }
}
