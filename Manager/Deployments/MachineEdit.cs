using System.Text.Json;

namespace Manager;

internal record MachineVersion(DateTime Time, string Digest)
{
    internal static MachineVersion From(MachineRevision version) => new(version.Time, version.Snapshot.Digest);
    internal string ShortDigest => Digest[..16];
}

internal record LabelChange(string Key, string? Before, string? After);

// Prior deployments stored only VmId, Before, Key and Value. A rollback stores
// a reference to sealed history, never a client-supplied map of replacements.
internal record MachineEdit(string VmId, string Before, string? Key, string? Value, MachineVersion? Rollback = null)
{
    internal static MachineEdit Restore(MachineView view, MachineRevision source) =>
        new(view.VmId, view.Current.Digest, null, null, MachineVersion.From(source));

    internal LabelChange[] Review(MachineSnapshot current, MachineRevision[] history)
    {
        if (current.Digest != Before) throw new SafeError("Configuration changed after review.");
        if (Rollback == null)
        {
            if (Key == null || Value == null || current.Labels.GetValueOrDefault(Key) == Value)
                throw new SafeError("Enter a different label value.");
            MachineSnapshot.ValidateLabel(Key, Value);
            return [new(Key, current.Labels.GetValueOrDefault(Key), Value)];
        }

        if (Key != null || Value != null || history.Length < 2 || current.Digest != history[^1].Snapshot.Digest)
            throw new SafeError("Resolve configuration drift and inspect the machine before rolling back labels.");
        var target = history.SkipLast(1).SingleOrDefault(v => MachineVersion.From(v) == Rollback)?.Snapshot;
        if (target == null || target.Role != current.Role)
            throw new SafeError("That version is no longer available for this VM. Inspect its history again.");
        foreach (var (key, value) in target.Labels)
            MachineSnapshot.ValidateLabel(key, value);
        var changes = Differences(current, target);
        if (changes.Length == 0) throw new SafeError("These versions have the same scheduling labels.");
        return changes;
    }

    internal static LabelChange[] Differences(MachineSnapshot current, MachineSnapshot target) =>
        MachineSnapshot.Editable.Select(key => new LabelChange(key,
            current.Labels.GetValueOrDefault(key), target.Labels.GetValueOrDefault(key)))
            .Where(change => change.Before != change.After).ToArray();

    internal static string Patch(LabelChange[] changes)
    {
        if (changes.Length == 0) throw new SafeError("No labels changed.");
        Dictionary<string, object> labels = [];
        foreach (var change in changes)
        {
            if (!MachineSnapshot.Editable.Contains(change.Key))
                throw new SafeError("Unsupported scheduling label.");
            if (change.After != null)
            {
                MachineSnapshot.ValidateLabel(change.Key, change.After);
                labels.Add(change.Key, change.After);
            }
            else
            {
                // Talos strategic merge requires a delete selector to remove one
                // map entry. A YAML null leaves the previous value in place.
                labels.Add(change.Key, new Dictionary<string, string> { ["$patch"] = "delete" });
            }
        }
        return JsonSerializer.Serialize(new { apiVersion = "v1alpha1", kind = "KubeNodeConfig", labels });
    }

    internal static void Verify(MachineSnapshot before, MachineSnapshot after, LabelChange[] changes)
    {
        var expected = new Dictionary<string, string>(before.Labels);
        foreach (var change in changes)
        {
            if (change.After == null) expected.Remove(change.Key);
            else expected[change.Key] = change.After;
        }
        if (before.ProtectedDigest == null || after.ProtectedDigest != before.ProtectedDigest ||
            expected.Count != after.Labels.Count || expected.Any(pair => after.Labels.GetValueOrDefault(pair.Key) != pair.Value))
            throw new SafeError("Configuration readback differs from the reviewed changes.");
    }
}
