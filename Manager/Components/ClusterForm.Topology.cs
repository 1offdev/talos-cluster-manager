namespace Manager.Components;

public partial class ClusterForm
{
    private int controlCount = 3, workerCount = 2;
    private bool schedule, separate, acceptOverrides;
    private string preset = "Standard", groupType = "application";
    private readonly List<GroupInput> groups = [];
    private int Count => controlCount + workerCount + groups.Sum(g => g.Count);
    private void Preset()
    {
        (controlCount, workerCount, schedule) = preset switch
        {
            "Sandbox" => (1, 0, true),
            "Development" => (1, 1, false),
            "Compact" => (3, 0, true),
            _ => (3, 2, false)
        };
        separate = false;
    }

    private void AddGroup()
    {
        var group = new GroupInput { Name = groupType, Labels = "workload=" + groupType };
        if (groupType is "storage" or "database" or "runner")
        {
            group.Cpu = 8;
            group.Ram = 16;
            group.Taints = $"workload={groupType}:NoSchedule";
        }
        if (groupType == "storage") group.Count = 4;
        if (groupType == "runner") group.Disk = 100;
        groups.Add(group);
    }
}
