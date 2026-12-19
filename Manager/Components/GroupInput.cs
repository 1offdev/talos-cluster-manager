namespace Manager.Components;

internal sealed class GroupInput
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
