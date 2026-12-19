using Manager;
using Microsoft.Extensions.DependencyInjection;

static class ImageChecks
{
    sealed class Stub(Func<HttpResponseMessage> send) : HttpMessageHandler, IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(this, disposeHandler: false);
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(send());
    }

    public static async Task VerifyCache(string cache, bool download, string version = TalosEngine.Version)
    {
        using var offline = new Stub(() => throw new Exception("Unexpected network access on cache hit"));
        if (download)
        {
            var collection = new ServiceCollection();
            ImageFactory.Register(collection);
            await using var services = collection.BuildServiceProvider();
            await ImageFactory.Acquire(services.GetRequiredService<IHttpClientFactory>(), default, cache, version);
        }
        await ImageFactory.Acquire(offline, default, cache, version);
        Console.WriteLine("PASS pinned OVA integrity and offline cache hit");
    }

    public static async Task Run(string root)
    {
        var cache = Path.Combine(root, "images");
        async Task Reject(Func<HttpResponseMessage> send, string expected)
        {
            using var stub = new Stub(send);
            try { await ImageFactory.Acquire(stub, default, cache); throw new Exception("Unexpected success"); }
            catch (SafeError e) when (e.Message.Contains(expected) && !e.Message.Contains("secret")) { }
            if (Directory.EnumerateFiles(cache).Any()) throw new Exception("Partial OVA retained");
        }
        static HttpResponseMessage Redirect(string url) => new(System.Net.HttpStatusCode.Found)
        {
            Headers = { Location = new Uri(url) }
        };
        const string asset = "https://assets.factory.talos.dev/download?signature=secret";
        var requests = 0;
        await Reject(() => ++requests == 1 ? Redirect(asset) : new(System.Net.HttpStatusCode.Forbidden),
            "HTTP 403 from assets.factory.talos.dev");
        requests = 0;
        await Reject(() => ++requests == 1 ? Redirect(asset) : throw new HttpRequestException(HttpRequestError.SecureConnectionError, "secret"),
            "assets.factory.talos.dev failed. TLS");
        await Reject(() => Redirect(asset), "Unexpected");
        await Reject(() => Redirect("http://assets.factory.talos.dev/secret"), "Unexpected");
        await Reject(() => Redirect("https://example.invalid/secret"), "Unexpected");
        await Reject(() => throw new HttpRequestException(HttpRequestError.ProxyTunnelError, "secret"), "proxy");
        await Reject(() => throw new HttpRequestException(HttpRequestError.SecureConnectionError, "secret"), "TLS");
        await Reject(() => throw new HttpRequestException(HttpRequestError.NameResolutionError, "secret"), "DNS");
        await Reject(() => throw new TaskCanceledException("secret"), "timed out");
        await Reject(() => new(System.Net.HttpStatusCode.OK) { Content = new StringContent("secret") }, "integrity");
        var pin = Release.Get("v1.14.6");
        if (!ImageFactory.Url(pin).EndsWith("/v1.14.6/vmware-amd64.ova")) throw new Exception("Incorrect fallback version");
        var sample = "verified"u8.ToArray();
        var small = pin with { Size = sample.Length, Digest = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(sample)) };
        var path = await ImageFactory.Import(new MemoryStream(sample), small, default, cache);
        foreach (var input in new[] { sample[..^1], new byte[sample.Length], new byte[sample.Length + 1] })
        {
            try { await ImageFactory.Import(new MemoryStream(input), small, default, cache); throw new Exception("Invalid upload accepted"); }
            catch (SafeError e) when (e.Message.Contains("integrity")) { }
            if (!File.ReadAllBytes(path).SequenceEqual(sample) || Directory.GetFiles(cache).Length != 1)
                throw new Exception("Upload damaged cache or left partial data");
        }
        var blocked = Path.Combine(root, "file");
        File.WriteAllText(blocked, "");
        using var never = new Stub(() => throw new Exception("Unexpected network access"));
        try { await ImageFactory.Acquire(never, default, blocked); throw new Exception("Expected cache failure"); }
        catch (SafeError e) when (e.Message.Contains("OVA cache")) { }
        Console.WriteLine("PASS OVA errors, redaction, integrity and partial cleanup");
    }
}
