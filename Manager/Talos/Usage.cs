using System.Globalization;
using System.Text.Json;

namespace Manager;

public record Usage(double Cpu, double Memory)
{
    internal static Usage? Parse(string inventory, string metrics)
    {
        using var nodes = JsonDocument.Parse(inventory);
        using var readings = JsonDocument.Parse(metrics);
        static string Name(JsonElement item) => item.GetProperty("metadata").GetProperty("name").GetString()!;
        var names = nodes.RootElement.GetProperty("items").EnumerateArray().Select(Name).ToHashSet();
        double cpu = 0, bytes = 0;
        foreach (var item in readings.RootElement.GetProperty("items").EnumerateArray())
        {
            if (!names.Remove(Name(item))) return null;
            var usage = item.GetProperty("usage");
            cpu += Quantity(usage.GetProperty("cpu").GetString()!);
            bytes += Quantity(usage.GetProperty("memory").GetString()!);
        }
        return names.Count == 0 && double.IsFinite(cpu + bytes) ? new(cpu, bytes / (1L << 30)) : null;
    }

    private static double Quantity(string value)
    {
        var suffix = value.TrimStart("0123456789.".ToCharArray());
        var scale = suffix switch
        {
            "" => 1,
            "n" => 1e-9,
            "u" => 1e-6,
            "m" => 1e-3,
            "Ki" => 1024,
            "Mi" => 1 << 20,
            "Gi" => 1 << 30,
            "Ti" => 1L << 40,
            "k" => 1e3,
            "M" => 1e6,
            "G" => 1e9,
            _ => double.NaN
        };
        return double.Parse(value[..^suffix.Length], CultureInfo.InvariantCulture) * scale;
    }
}
