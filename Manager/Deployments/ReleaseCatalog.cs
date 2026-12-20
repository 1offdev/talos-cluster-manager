using Microsoft.EntityFrameworkCore;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Manager;

// Fixed public endpoints only. Never forward a cookie, token, inventory identifier,
// installed version or other user configuration. An upstream tag is advisory.
internal sealed record ReleaseSource(string Id, string Project, string Prefix)
{
    internal static readonly ReleaseSource Manager = new("manager", "1offdev/talos-cluster-manager", "v");
    internal static readonly ReleaseSource[] Tools =
    [
        new("govc", "vmware/govmomi", "v"),
        new("talosctl", "siderolabs/talos", "v"),
        new("kubectl", "kubernetes/kubernetes", "v"),
        new("litestream", "benbjohnson/litestream", "v"),
        new("helm", "helm/helm", "v"),
        new("argocd", "argoproj/argo-cd", "v")
    ];
    internal static readonly ReleaseSource[] Integrations =
    [
        new("cpi", "kubernetes/cloud-provider-vsphere", "vsphere-cpi-chart-"),
        new("csi", "kubernetes-sigs/vsphere-csi-driver", "v"),
        new("gateway", "envoyproxy/gateway", "v"),
        new("metallb", "metallb/metallb", "metallb-chart-"),
        new("f5", "F5Networks/charts", "f5-bigip-ctlr-"),
        new("kyverno", "kyverno/kyverno", "v"),
        new("trivy", "aquasecurity/helm-charts", "trivy-operator-"),
        new("external-secrets", "external-secrets/external-secrets", "helm-chart-"),
        new("cert-manager", "cert-manager/cert-manager", "v"),
        new("falco", "falcosecurity/charts", "falco-"),
        new("kube-bench", "aquasecurity/kube-bench", "v"),
        new("kubearmor", "kubearmor/charts", "v"),
        new("sigstore", "sigstore/helm-charts", "policy-controller-"),
        new("spire", "spiffe/helm-charts-hardened", "spire-"),
        new("velero", "vmware-tanzu/helm-charts", "velero-"),
        new("falcon", "CrowdStrike/falcon-operator", "v"),
        new("arc", "actions/actions-runner-controller", "gha-runner-scale-set-"),
        new("metrics", "prometheus-community/helm-charts", "kube-prometheus-stack-"),
        new("argo", "argoproj/argo-helm", "argo-cd-"),
        new("flux", "fluxcd/flux2", "v")
    ];

    // The optional Flux CLI and the Flux controller share a release feed.
    internal static readonly ReleaseSource[] Sources = [Manager, .. Tools, .. Integrations];

    private static string? ManagerTag { get; } = typeof(ReleaseSource).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .FirstOrDefault(a => a.Key == "ManagerRelease")?.Value;
    internal static string ManagerBuild { get; } = ManagerTag ?? SourceBuild();

    private static string SourceBuild()
    {
        var version = typeof(ReleaseSource).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        var revision = version?.Split('+', 2).ElementAtOrDefault(1);
        return revision is { Length: 40 or 64 } && revision.All(char.IsAsciiHexDigit)
            ? $"Source build · {revision[..8]}" : "Source build";
    }

    internal string Label => Id == "manager" ? "Talos Cluster Manager" : Tools.Contains(this) ? Id : AddOn.Get(Id).Label;
    internal string? Current => Id == "manager" ? ManagerTag?.TrimStart('v') :
        Tools.Contains(this) ? Toolchain.Current.Pin(Id).Version : AddOn.Get(Id).Version;
    internal string Page => $"https://github.com/{Project}/" + (Id == "f5" ? "tree/gh-pages/stable" : "releases");
    internal string Path => $"repos/{Project}/" + (Id == "f5" ? "contents/stable?ref=gh-pages" :
        // Kyverno publishes hundreds of assets per release. Its 100-entry response exceeds both client limits.
        Id == "kyverno" ? "releases?per_page=20" : Tools.Contains(this) ? "releases/latest" : "releases?per_page=100");

    private static (Version Core, int Preview)? Order(string? version)
    {
        if (version == null || !Regex.IsMatch(version, @"\A[0-9]+\.[0-9]+\.[0-9]+(?:-preview\.[0-9]+)?\z")) return null;
        var parts = version.Split("-preview.");
        if (!Version.TryParse(parts[0], out var core)) return null;
        if (parts.Length == 1) return (core, int.MaxValue);
        return int.TryParse(parts[1], out var preview) && preview < int.MaxValue ? (core, preview) : null;
    }

    internal static bool ValidVersion(string version) => Order(version) != null;

    internal static string Compare(string? current, string? upstream)
    {
        if (Order(upstream) is not { } target) return "Unavailable";
        if (Order(current) is not { } local) return "Source build";
        return target.CompareTo(local) switch { > 0 => "Newer release", 0 => "Same version", _ => "No newer match" };
    }

    internal UpstreamRelease? Select(JsonElement entries)
    {
        if (Tools.Contains(this))
        {
            var tag = entries.GetProperty("tag_name").GetString();
            if (tag == null || !tag.StartsWith(Prefix, StringComparison.Ordinal) ||
                entries.GetProperty("draft").GetBoolean() || entries.GetProperty("prerelease").GetBoolean()) return null;
            var version = tag[Prefix.Length..];
            return !version.Contains('-') && Order(version) != null ? new(version, ReleasePage(entries, tag)) : null;
        }
        UpstreamRelease? best = null;
        foreach (var entry in entries.EnumerateArray())
        {
            var chart = Id == "f5";
            if (!chart && (entry.GetProperty("draft").GetBoolean() ||
                entry.GetProperty("prerelease").GetBoolean() && Id != "manager")) continue;
            var tag = entry.GetProperty(chart ? "name" : "tag_name").GetString();
            if (tag == null || !tag.StartsWith(Prefix, StringComparison.Ordinal)) continue;
            var value = tag[Prefix.Length..];
            if (chart)
            {
                if (!value.EndsWith(".tgz", StringComparison.Ordinal)) continue;
                value = value[..^4];
            }
            if (Id != "manager" && value.Contains('-')) continue;
            if (Order(value) is not { } rank || best != null && rank.CompareTo(Order(best.Version)!.Value) <= 0) continue;
            // Keep the URL paired with the winning release even in a shared chart repository.
            best = new(value, chart ? Page : ReleasePage(entry, tag));
        }
        return best;
    }

    private string ReleasePage(JsonElement entry, string tag)
    {
        // Accept GitHub's link only within this repository's releases and for this exact tag.
        if (entry.TryGetProperty("html_url", out var url) && url.ValueKind == JsonValueKind.String &&
            Uri.TryCreate(url.GetString(), UriKind.Absolute, out var link) &&
            link.AbsoluteUri.StartsWith(Page + "/", StringComparison.OrdinalIgnoreCase) &&
            link.AbsoluteUri.EndsWith("/" + tag, StringComparison.Ordinal))
            return link.AbsoluteUri;
        return $"{Page}/tag/{Uri.EscapeDataString(tag)}";
    }
}

internal record UpstreamRelease(string Version, string Page);
internal record ReleaseSnapshot(DateTime Checked, Dictionary<string, UpstreamRelease?> Releases);

internal sealed class ReleaseCatalog(IHttpClientFactory factory)
{
    private readonly SemaphoreSlim gate = new(1);
    private volatile ReleaseSnapshot? snapshot;
    internal ReleaseSnapshot? Latest => snapshot;

    internal async Task<ReleaseSnapshot> Check(CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            if (snapshot is { } recent && recent.Checked.AddMinutes(15) > DateTime.UtcNow) return recent;
            using var client = factory.CreateClient("ReleaseMetadata");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            var results = new Dictionary<string, UpstreamRelease?>();
            foreach (var source in ReleaseSource.Sources)
            {
                ct.ThrowIfCancellationRequested();
                results[source.Id] = null;
                if (timeout.IsCancellationRequested) continue;
                try
                {
                    using var response = await client.GetAsync(source.Path, timeout.Token);
                    if ((int)response.StatusCode is 403 or 429) break;
                    if (!response.IsSuccessStatusCode) continue;
                    using var json = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(timeout.Token),
                        cancellationToken: timeout.Token);
                    results[source.Id] = source.Select(json.RootElement);
                }
                catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException
                    or KeyNotFoundException or InvalidOperationException)
                { ct.ThrowIfCancellationRequested(); }
            }
            return snapshot = new(DateTime.UtcNow, results);
        }
        finally { gate.Release(); }
    }
}

internal sealed record RecordedInstallation(string App, string Cluster, string Version);

public partial class ConsoleService
{
    internal async Task<RecordedInstallation[]> InstalledIntegrations(CancellationToken ct)
    {
        await using var db = await Authorized();
        return await ReadInstallations(db, ct);
    }

    internal static Task<RecordedInstallation[]> ReadInstallations(Store db, CancellationToken ct) =>
        db.Database.SqlQueryRaw<RecordedInstallation>("""
            SELECT i.App, j.Name AS Cluster, i.Version
            FROM Integrations i JOIN Jobs j ON j.Id = i.JobId
            WHERE i.Status = 'Installed' AND j.Status <> 'Destroyed'
            ORDER BY j.Name
            """).ToArrayAsync(ct);


    internal async Task CheckReleases(ReleaseCatalog catalog, CancellationToken ct)
    {
        await using var db = await Authorized();
        await Audit.Write(db, "admin", "Inventory", "Requested public release comparison");
        await catalog.Check(ct);
    }
}
