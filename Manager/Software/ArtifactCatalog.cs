namespace Manager;

internal sealed record Artifact(string Id, string Label, string Category, string Version, string Url,
    string Digest, long Limit, Release? Image = null, AddOn? Integration = null)
{
    internal string[] Digests => Image?.Digests ?? [Digest];
    internal string FileName => Path.GetFileName(new Uri(Url).AbsolutePath);
}

internal static class ArtifactCatalog
{
    internal static readonly Artifact[] Items = AllPlatforms().ToArray();

    internal static Artifact Tool(ToolPin pin, string platform) =>
        new($"cli-{platform}-{pin.Name}", $"{pin.Name} · {platform}", $"CLI · {platform}",
            pin.Version, pin.Url, pin.Archive ?? pin.Digest, pin.DownloadLimit);

    internal static Artifact Get(string id) =>
        Items.SingleOrDefault(item => item.Id == id) ?? throw new SafeError("Choose an approved artifact.");

    internal static IEnumerable<Artifact> AllPlatforms()
    {
        foreach (var image in Release.Supported)
            yield return new("ova-" + image.Version, "Talos VMware", "VMware OVA", image.Version,
                ImageFactory.Url(image), image.Digest, image.Size, image);
        yield return CiliumBootstrap.Chart;
        foreach (var app in AddOn.Catalog.Where(app => app.Url != ""))
            yield return new("integration-" + app.Id, app.Label, "Integration", app.Version, app.Url,
                app.Sha256, 16L << 20, Integration: app);
        foreach (var platform in new[] { "linux-arm64", "linux-amd64", "darwin-arm64", "darwin-amd64" })
            foreach (var pin in new Toolchain(platform: platform).AllPins) yield return Tool(pin, platform);
    }
}
