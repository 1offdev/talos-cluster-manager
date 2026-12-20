using System.Globalization;
using System.Text.RegularExpressions;

namespace Manager;

// Only project approved values from the displayed record. Never serialize a whole Plan or Node.
internal static class SelectionContext
{
    // Reject noncanonical values before exposing them to the picker.
    internal static string Address(string? ip) => ip is { Length: <= 15 } && System.Net.IPAddress.TryParse(ip, out var parsed)
            && parsed.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork && parsed.ToString() == ip
            ? ip : "not recorded";

    internal static string ApiAddress(Job job) => job.Status == "Destroyed"
        ? $"Former Kubernetes API address — {Address(job.Vip)}. This historical record does not show current use."
        : $"Recorded Kubernetes API address — {Address(job.Vip)}.";

    internal static string Network(string? ip, string? mac)
    {
        var address = Address(ip);
        var hardware = mac is { Length: 17 } && Regex.IsMatch(mac, @"\A(?:[A-Fa-f0-9]{2}:){5}[A-Fa-f0-9]{2}\z")
            ? mac : "not recorded";
        return $"Last recorded for this VM — IP {address} · MAC {hardware}. " +
            "The IP is the node’s network address and may change with DHCP. The MAC identifies its virtual network adapter.";
    }

    internal static string? For(Plan plan) => plan.Imported ? null : For(plan.ControlCount, plan.WorkerCount,
        plan.ControlCpu, plan.ControlRam, plan.WorkerCpu, plan.WorkerRam, plan.Disk, plan.ScheduleControls,
        plan.SeparateControls, !string.IsNullOrEmpty(plan.CiliumVersion), plan.Groups ?? []);

    internal static string? For(int controls, int workers, int controlCpu, int controlRam, int workerCpu, int workerRam,
        int disk, bool schedule, bool separate, bool cilium, WorkerGroup[] groups)
    {
        if (groups.Length > 12 || groups.Any(g => g.Count is < 1 or > 24 || g.Cpu is < 2 or > 64 ||
            g.Ram is < 4 or > 256 || g.Disk is < 50 or > 2048)) return null;
        int[] values = [controls, workers, controlCpu, controlRam, workerCpu, workerRam, disk,
            schedule ? 1 : 0, separate ? 1 : 0, cilium ? 1 : 0, groups.Sum(g => g.Count),
            groups.Sum(g => g.Count * g.Cpu), groups.Sum(g => g.Count * g.Ram), groups.Sum(g => g.Count * g.Disk),
            groups.Where(g => g.SeparateHosts).Select(g => g.Count).DefaultIfEmpty().Max()];
        return string.Join(',', values);
    }

    internal static string? Explain(string? context, string question, HelpTopic? topic)
    {
        if (context is not { Length: > 0 and <= 96 }) return null;
        var parts = context.Split(',');
        if (parts is ["logs", var files, var size] &&
            int.TryParse(files, NumberStyles.None, CultureInfo.InvariantCulture, out int countFiles) && countFiles is >= 1 and <= 10 &&
            int.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out int mib) && mib is 1 or 2 or 5 or 10 or 20)
            return $"These settings allow up to {countFiles * mib} MiB for {countFiles} log files at {mib} MiB each.";
        if (parts.Length != 15) return null;
        Span<int> numbers = stackalloc int[15];
        for (int i = 0; i < parts.Length; i++)
            if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out numbers[i])) return null;

        if (numbers is not [
            (1 or 3) and var controls, <= 24 and var workers,
            >= 2 and <= 64 and var controlCpu, >= 4 and <= 256 and var controlRam,
            >= 2 and <= 64 and var workerCpu, >= 4 and <= 256 and var workerRam, >= 50 and <= 2048 and var vmDisk,
            <= 1 and var schedule, <= 1 and var separate, <= 1 and var cilium,
            <= 24 and var grouped, <= 1536 and var groupCpu, <= 6144 and var groupRam,
            <= 49152 and var groupDisk, <= 24 and var groupHosts]) return null;
        int total = controls + workers + grouped;
        if (total > 25 || groupHosts > grouped || groupCpu < grouped * 2 || groupCpu > grouped * 64 ||
            groupRam < grouped * 4 || groupRam > grouped * 256 || groupDisk < grouped * 50 || groupDisk > grouped * 2048)
            return null;
        int cpu = controls * controlCpu + workers * workerCpu + groupCpu;
        int ram = controls * controlRam + workers * workerRam + groupRam;
        int disk = (controls + workers) * vmDisk + groupDisk;
        var words = HelpEngine.Words(question).ToHashSet();
        if (topic?.Id == "drs" || words.Contains("host"))
        {
            int hosts = Math.Max(separate == 1 ? controls : 0, groupHosts);
            if (hosts <= 1 && controls == 1) return "There is just one control plane and no worker group has host separation enabled.";
            return hosts > 1
                ? $"The largest separated set needs at least {hosts} eligible ESXi hosts. Different sets can share hosts. Verify spare capacity for maintenance."
                : $"No host separation is selected. Spreading all {controls} control-plane VMs across separate hosts would require {controls} eligible hosts.";
        }
        var change = Regex.Match(question, @"\b(?:to|use|choose|try|set it at)\s+([0-9]{1,4})\b(?![.,][0-9])", RegexOptions.IgnoreCase);
        if (change.Success && Regex.IsMatch(question, @"\b(?:GiB|GB)\b", RegexOptions.IgnoreCase) &&
            (topic == null || topic == FieldGuide.CapacityRequired || topic?.Id is "controls" or "workers" or "topology"))
            return $"The plan uses {ram} GiB RAM and {disk} GiB disk. Select Worker RAM ({workerRam} GiB), control plane RAM ({controlRam} GiB) or disk per VM ({vmDisk} GiB) to calculate that change.";
        if (topic?.Id is "controls" or "workers" && change.Success && int.TryParse(change.Groups[1].Value, out int requested))
        {
            bool control = topic.Id == "controls";
            if (control && requested is not (1 or 3)) return "Choose one or three control planes. Two voters cannot tolerate a single failure.";
            int delta = requested - (control ? controls : workers);
            if (total + delta > 25) return "That change would exceed the 25 VM limit, including named worker groups.";
            string effect = control ? requested == 1 ? "One control plane has no failover." : "Three healthy voters can tolerate one failure."
                : "Changing workers does not change etcd quorum.";
            return $"With {requested} {(control ? "control-plane" : "general worker")} VMs, the plan would need {total + delta} DHCP leases, " +
                $"{cpu + delta * (control ? controlCpu : workerCpu)} vCPUs, {ram + delta * (control ? controlRam : workerRam)} GiB RAM " +
                $"and {disk + delta * vmDisk} GiB disk. {effect}";
        }
        if (topic?.Id == "controls" || topic == FieldGuide.EtcdResponses || words.Overlaps(["quorum", "failures", "lose", "redundancy"]))
            return controls == 3
                ? "The plan has three control planes. Once all three join etcd, two reachable voters maintain quorum through one failure. Workers do not vote."
                : "The plan has a single control plane. Losing it takes the API offline even if all workers stay healthy.";
        if (topic == FieldGuide.PodNetwork || topic?.Id == "cilium")
            return cilium == 1 ? "The plan uses Cilium with Hubble." : "The plan uses Flannel.";
        if (topic?.Id is "vip" or "dhcp" || topic == FieldGuide.ReservedKubernetesVIP)
            return $"Plan for {total} DHCP leases plus a separate reserved API VIP.";
        if (topic == FieldGuide.WorkerRAM || topic == FieldGuide.ControlPlaneRAM ||
            topic == FieldGuide.WorkerVCPUs || topic == FieldGuide.ControlPlaneVCPUs || topic == FieldGuide.DiskPerVM)
        {
            bool memory = topic == FieldGuide.WorkerRAM || topic == FieldGuide.ControlPlaneRAM;
            bool general = topic == FieldGuide.WorkerRAM || topic == FieldGuide.WorkerVCPUs;
            bool disks = topic == FieldGuide.DiskPerVM;
            int count = disks ? controls + workers : general ? workers : controls;
            if (count == 0) return "There are no general workers. Named worker groups use their own sizing.";
            int current = disks ? vmDisk : general ? (memory ? workerRam : workerCpu) : (memory ? controlRam : controlCpu);
            int sum = disks ? disk : memory ? ram : cpu;
            string unit = disks ? "GiB disk" : memory ? "GiB RAM" : "vCPUs";
            var answer = $"This setting applies to {count} {(count == 1 ? "VM" : "VMs")} at {current} {unit} each. The plan totals {sum} {unit} including any named groups.";
            if (change.Success && int.TryParse(change.Groups[1].Value, out int proposed))
            {
                var (min, max) = disks ? (50, 2048) : memory ? (4, 256) : (2, 64);
                answer += proposed < min || proposed > max ? $" Choose {min}–{max} {unit} per VM."
                    : $" Changing this to {proposed} would bring the total to {sum + count * (proposed - current)} {unit}.";
            }
            return answer;
        }
        if (topic?.Id is "topology" or "workers" or "create" or "machines" or "storage" ||
            topic == FieldGuide.CapacityRequired || topic == FieldGuide.TopologyPreset || topic == FieldGuide.WorkerGroup ||
            words.Overlaps(["capacity", "ram", "cpu", "disk", "total"]))
        {
            var scheduling = schedule == 1 ? "allowed" : "disabled";
            return $"The plan has {controls} control-plane and {workers + grouped} worker VMs ({grouped} in named groups), totaling {cpu} vCPUs, {ram} GiB RAM and {disk} GiB disk. Control-plane workloads are {scheduling}.";
        }
        return null;
    }
}
