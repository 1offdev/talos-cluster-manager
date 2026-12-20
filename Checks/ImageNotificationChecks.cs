using Manager;

internal sealed class ImageNotificationChecks : HttpMessageHandler, IHttpClientFactory
{
    private int requests;
    private string pin = "v0.1.0-preview.10";
    public HttpClient CreateClient(string name) => new(this, false);

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        if (request.RequestUri?.AbsoluteUri != "https://raw.githubusercontent.com/1offdev/talos-cluster-manager/main/.env.example")
            throw new Exception("Unexpected update endpoint");
        requests++;
        return Task.FromResult(new HttpResponseMessage
        {
            Content = new StringContent($"# Example\nTALOS_MANAGER_IMAGE={ManagerUpdates.Repository}:{pin}\n")
        });
    }

    internal static async Task Run(string root)
    {
        var http = new ImageNotificationChecks();
        using var updates = new ManagerUpdates(http, root, "0.1.0-preview.9");
        await updates.Refresh(default);
        if (http.requests != 0) throw new Exception("Unrequested update check");
        await updates.Configure(true, default);
        await updates.Refresh(default);
        if (updates.Available != http.pin || http.requests != 1) throw new Exception("Expected cached update");
        using var restarted = new ManagerUpdates(http, root, "0.1.0-preview.10");
        await restarted.Refresh(default);
        if (!restarted.Enabled || restarted.Available != null || restarted.Latest?.Tag != http.pin)
            throw new Exception("Unexpected notification on restart");
        await updates.Configure(false, default);
        http.pin = "v0.1.0-preview.11;invalid";
        await updates.Configure(true, default);
        if (updates.Available != null || updates.Latest?.Tag != null) throw new Exception("Unsafe image accepted");
        await updates.Configure(false, default);
        Console.WriteLine("PASS opt-in manager notifications, daily cache, restart, matching and invalid image tags");
    }
}
