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

    private sealed class GroupInput
    {
        public string Name = "", Labels = "", Taints = "";
        public int Count = 2, Cpu = 4, Ram = 8, Disk = 50;
        public bool Separate;
        public string Pool = "", Network = "", Datastore = "", Folder = "";
        static string? Value(string input) => string.IsNullOrWhiteSpace(input) ? null : input.Trim();
        public string EffectiveLabels => string.Join(", ", ToGroup().EffectiveLabels().Select(pair => $"{pair.Key}={pair.Value}"));
        public WorkerGroup ToGroup() => new(Name.Trim(), Count, Cpu, Ram, Disk, Value(Labels), Value(Taints),
            Value(Pool), Value(Datastore), Value(Network), Value(Folder), Separate);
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
