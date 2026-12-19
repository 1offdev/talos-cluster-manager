using System.Text.RegularExpressions;

namespace Manager;

internal record Release(string Version, string Digest, long Size, string? PreviousDigest = null)
{
    internal string[] Digests => PreviousDigest == null ? [Digest] : [Digest, PreviousDigest];

    internal static readonly Release[] Supported =
    [
        new(TalosEngine.Version, "b24fa30f5d08ac41ef60baf96b0db584d4922540b340e00f785bf1a90bcf5614", 252405760),
        new("v1.14.7", "2636769056f52fad241ad94e1486686df6bd92b547262e8256d0a300eb980f03", 252856320,
            "21c2f0bfeb07335d9f19dff4f75f9a9464629366d54837f964d918a46da94cfb"),
        new("v1.14.6", "7259ba55ecaa2452c52e718f943545804c0ade583c068db9ee6d34e08ea65de7", 252682240)
    ];
    internal static readonly string[] Kubernetes = [TalosEngine.Kubernetes, "1.37.0"];

    internal static Release Get(string version) => Supported.SingleOrDefault(x => x.Version == version)
        ?? throw new SafeError("Choose a verified Talos release.");

    internal static void Validate(Plan plan)
    {
        Get(plan.TalosVersion);
        if (!Kubernetes.Contains(plan.KubernetesVersion)) throw new SafeError("Choose a supported Kubernetes version.");
        if (plan.CiliumVersion is not (null or CiliumBootstrap.Version))
            throw new SafeError("Choose the approved Cilium version or use Flannel.");
        if (plan.Labels == null) return;
        var pairs = plan.Labels.Split(',', StringSplitOptions.TrimEntries);
        if (plan.Labels.Length > 256 || pairs.Any(p => !Regex.IsMatch(p, @"\A[\w.-]{1,63}=[\w.-]{1,63}\z")) ||
            pairs.Select(p => p.Split('=')[0]).Distinct().Count() != pairs.Length)
            throw new SafeError("Use unique key=value labels separated by commas. Use letters, numbers, underscores, dots or hyphens.");
    }
}
