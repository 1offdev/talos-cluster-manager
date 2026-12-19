using Manager;

// Opt in explicitly. This bypasses caches and mirrors and never executes downloaded tools.
internal static class SourceChecks
{
    internal static async Task Run(string root)
    {
        var assets = ArtifactCatalog.AllPlatforms().ToArray();
        if (assets.Length == 0) throw new Exception("No approved sources to verify.");

        var results = new string[assets.Length];
        var failed = 0;
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(40));
        var options = new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = deadline.Token };
        await Parallel.ForEachAsync(Enumerable.Range(0, assets.Length), options, async (index, ct) =>
        {
            var asset = assets[index];
            var path = Path.Combine(root, $"source-{index}");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            string result;
            try
            {
                await ArtifactDownloads.Official(asset, path, timeout.Token);
                result = $"Verified ({new FileInfo(path).Length:N0} bytes)";
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                Interlocked.Increment(ref failed);
                // Redirect URLs can include signed queries. Never log HTTP bodies or raw exceptions.
                result = error switch
                {
                    OperationCanceledException => "Timed out",
                    HttpRequestException { StatusCode: { } status } => $"HTTP {(int)status}",
                    HttpRequestException http => $"Transport failure ({http.HttpRequestError})",
                    SafeError safe => safe.Message,
                    _ => $"Failed ({error.GetType().Name})"
                };
            }
            finally { File.Delete(path); }

            Console.WriteLine($"{asset.Id} {asset.Version} · {result}");
            results[index] = $"| {asset.Id} | {asset.Version} | {result} |";
        });
        if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { } summary)
            await File.AppendAllLinesAsync(summary, [
                $"### Approved software downloads · {assets.Length - failed} of {assets.Length} verified", "",
                "| Artifact | Version | Result |", "|---|---|---|", .. results
            ]);
        if (failed != 0) throw new Exception($"{failed} approved software downloads failed verification.");
    }
}
