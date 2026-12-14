using System.Text.Json;

namespace Manager;

public record VmSample(string Machine, string HostId, string Host, string Power,
    long? CpuMhz, long? ActiveMemoryMb, long? CommittedBytes, long? UptimeSeconds, Node? Identity = null);
public record HostReport(VmSample[] Machines, PerformancePoint[] Counters);

public sealed partial class Vmware
{
    internal async Task<HostReport> MonitorHosts(Connection c, Plan plan, Node[] nodes, CancellationToken ct)
    {
        VerifyParent(plan.Placement);
        var vc = new Govc(tools, c, ct);
        Datacenter(plan.Placement, await vc.Instance());
        var hosts = new Dictionary<string, string>();
        var machines = new List<VmSample>();
        var ids = new Dictionary<string, string>();
        foreach (var node in nodes.Where(n => n.Id != null && !n.Removed && !n.Removing))
        {
            try
            {
                var vm = await vc.Read(node.Id!, [.. ObservationFields, "runtime.host", "summary.quickStats.overallCpuUsage",
                    "summary.quickStats.guestMemoryUsage", "summary.storage.committed", "summary.quickStats.uptimeSeconds"]);
                var identity = Observe(vm, node, plan.Target().ForNode(node), plan.Vip);
                var host = vm.Ref("runtime.host");
                if (host.StartsWith("HostSystem:") && !hosts.ContainsKey(host))
                {
                    try { hosts[host] = (await vc.Read(host, "name")).Text("name"); }
                    catch (SafeError) { hosts[host] = ""; }
                }
                long? Number(string key) => long.TryParse(vm.Text(key), out var value) && value >= 0 ? value : null;
                machines.Add(new(node.Name, host, hosts.GetValueOrDefault(host, ""), vm.Text("runtime.powerState"),
                    Number("summary.quickStats.overallCpuUsage"), Number("summary.quickStats.guestMemoryUsage"),
                    Number("summary.storage.committed"), Number("summary.quickStats.uptimeSeconds"), identity));
                ids.Add(vm.Id, node.Name);
            }
            catch (SafeError) { /* A missing or different VM must not be attributed to this node. */ }
        }
        if (ids.Count == 0) return new([], []);
        try
        {
            // One real-time PerformanceManager request for all verified VMs.
            var response = await vc.Run(["metric.sample", "-json", "-instance", "-", "-n", "30", .. ids.Keys,
                "cpu.usage.average", "mem.usage.average", "disk.usage.average", "net.usage.average"], 12);
            return new(machines.ToArray(), ParseCounters(response, ids, DateTimeOffset.UtcNow));
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return new(machines.ToArray(), []);
        }
    }

    internal static PerformancePoint[] ParseCounters(string json, Dictionary<string, string> ids, DateTimeOffset now)
    {
        using var doc = JsonDocument.Parse(json);
        var samples = new List<PerformancePoint>();
        foreach (var item in doc.RootElement.GetProperty("sample").EnumerateArray())
        {
            if (!ids.TryGetValue(ManagedObject.Reference(item.GetProperty("entity")), out var machine)) continue;
            var counters = item.GetProperty("value").EnumerateArray()
                .Where(c => c.GetProperty("instance").GetString() == "")
                .ToDictionary(c => c.GetProperty("name").GetString()!);
            int i = 0;
            foreach (var time in item.GetProperty("sampleInfo").EnumerateArray())
            {
                var index = i++;
                var stamp = time.GetProperty("timestamp").GetDateTimeOffset();
                if (stamp > now.AddMinutes(1) || stamp < now.AddHours(-24)) continue;
                double? Read(string key, bool percent)
                {
                    if (!counters.TryGetValue(key + ".usage.average", out var series) ||
                        series.GetProperty("unit").GetString() != (percent ? "percent" : "kiloBytesPerSecond")) return null;
                    var values = series.GetProperty("value");
                    if (values.GetArrayLength() <= index || !values[index].TryGetInt64(out var value) || value < 0) return null;
                    return percent ? value / 100d : value;
                }
                var point = new PerformancePoint(machine, stamp.ToUnixTimeSeconds(), Read("cpu", true),
                    Read("mem", true), Read("disk", false), Read("net", false));
                if (point.Cpu != null || point.Memory != null || point.Disk != null || point.Network != null) samples.Add(point);
            }
        }
        return samples.ToArray();
    }
}
