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

    public static async Task VerifyCache(string cache, bool download)
    {
        using var offline = new Stub(() => throw new Exception("Unexpected network access on cache hit"));
        if (download)
        {
            await using var services = new ServiceCollection().AddHttpClient().BuildServiceProvider();
            await ImageFactory.Acquire(services.GetRequiredService<IHttpClientFactory>(), default, cache);
        }
        await ImageFactory.Acquire(offline, default, cache);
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
        await Reject(() => new(System.Net.HttpStatusCode.Forbidden)
        {
            RequestMessage = new(HttpMethod.Get, "https://assets.factory.talos.dev/download?signature=secret")
        }, "HTTP 403 from assets.factory.talos.dev");
        await Reject(() => throw new HttpRequestException(HttpRequestError.SecureConnectionError, "secret"), "TLS");
        await Reject(() => throw new HttpRequestException(HttpRequestError.NameResolutionError, "secret"), "DNS");
        await Reject(() => throw new TaskCanceledException("secret"), "timed out");
        await Reject(() => new(System.Net.HttpStatusCode.OK) { Content = new StringContent("secret") }, "integrity");
        var blocked = Path.Combine(root, "file");
        File.WriteAllText(blocked, "");
        using var never = new Stub(() => throw new Exception("Unexpected network access"));
        try { await ImageFactory.Acquire(never, default, blocked); throw new Exception("Expected cache failure"); }
        catch (SafeError e) when (e.Message.Contains("OVA cache")) { }
        Console.WriteLine("PASS OVA errors, redaction, integrity and partial cleanup");
    }
}
