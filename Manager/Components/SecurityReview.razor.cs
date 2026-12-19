using Microsoft.AspNetCore.Components;

namespace Manager.Components;

public partial class SecurityReview
{
    [Parameter, EditorRequired] public int Id { get; set; }
    [Parameter, EditorRequired] public EventCallback OpenIntegrations { get; set; }
    private static readonly Dictionary<string, string> Commands = new()
    {
        ["Pod security labels"] = "kubectl get namespaces -L pod-security.kubernetes.io/enforce,pod-security.kubernetes.io/warn",
        ["Network policies"] = "kubectl get networkpolicies --all-namespaces",
        ["Role bindings"] = "kubectl get clusterrolebindings -o wide",
        ["CIS reports in Trivy"] = "kubectl get clustercompliancereports.aquasecurity.github.io -o wide",
        ["CIS assessment on one node"] = "kubectl -n kube-bench logs job/kube-bench",
        ["Image signature"] = "cosign verify --key cosign.pub registry.example.org/team/app@sha256:" + new string('0', 64)
    };
    private string command = "Pod security labels";
    private readonly CancellationTokenSource stop = new();
    private SecurityPosture? sample;
    private IntegrationState[]? history;
    private bool busy, error, attention;

    private async Task Refresh()
    {
        if (busy || stop.IsCancellationRequested) return;
        busy = true;
        var ct = stop.Token;
        try
        {
            history = (await Service.IntegrationHistory(Id)).Where(x => SecurityApps.IsSecurity(x.App)).ToArray();
            sample = await Service.SecurityReview(Id, ct);
            error = false;
        }
        catch (Exception)
        {
            sample = null;
            history = null;
            error = true;
        }
        finally { busy = false; }
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender) return;
        var ct = stop.Token;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var read = Refresh();
                StateHasChanged();
                await read;
                if (ct.IsCancellationRequested) return;
                StateHasChanged();
                await Task.Delay(TimeSpan.FromMinutes(1), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        stop.Dispose();
    }
}
