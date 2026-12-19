using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using System.Text;

namespace Manager.Components;

public partial class ExportReview
{
    [Parameter, EditorRequired] public Job Job { get; set; } = default!;
    [Parameter, EditorRequired] public string Mode { get; set; } = "";
    [Parameter] public string Initial { get; set; } = "";
    [Parameter] public IReadOnlyList<IntegrationState> History { get; set; } = [];
    [Parameter] public IReadOnlyList<PublicationStatus> Requests { get; set; } = [];
    [Parameter] public EventCallback Changed { get; set; }
    private readonly CancellationTokenSource stop = new();
    private string app = "", controller = "flux", directory = "", target = "", scope = "", thumbprint = "";
    private string repository = "", branch = "main", token = "", confirm = "";
    private string? message;
    private bool busy, publish, poolOnly;
    private int page, min, max = 2;
    private GitFile? review;
    private const int PageSize = 12000;
    private int Pages => (review!.Body.Length + PageSize - 1) / PageSize;
    private string PageText => review!.Body[(page * PageSize)..Math.Min(review.Body.Length, (page + 1) * PageSize)];
    private bool Verify => Mode == "verify";
    private bool Blocked => !poolOnly && controller == "argo" && !GitExport.Raw(AddOn.Get(app)) &&
        History.Any(h => h.App == app && h.Status == "Installed");
    private string Secret => app switch { "cpi" => "vsphere-cloud-secret", "csi" => "vsphere-config-secret", _ => "f5-bigip-ctlr-login" };
    private PublicationStatus? Previous => Requests.SingleOrDefault(x => x.App == app);
    private ExportPlan Plan => new(app, controller, directory, target, scope, thumbprint, min, max, poolOnly);

    protected override void OnInitialized()
    {
        app = Initial;
        directory = "clusters/" + Job.Name;
        if (History.Any(h => h.App == "argo" && h.Status == "Installed")) controller = "argo";
        Reset();
    }

    private void ClearConfirmation() => confirm = token = "";
    private void ClearFeedback() => message = null;
    private void ResetReview()
    {
        ClearConfirmation();
        ClearFeedback();
        page = 0;
        publish = false;
        review = null;
    }

    private void Reset()
    {
        ResetReview();
        poolOnly = false;
        scope = app == "arc-runners" ? RunnerSetup.Credential : "";
        thumbprint = target = "";
    }

    private async Task Run(Func<Task> action)
    {
        if (busy) return;
        busy = true;
        message = null;
        try { await action(); }
        catch (SafeError e) { message = e.Message; }
        catch (Exception) { message = "Cannot confirm this operation. Check your session and review the latest activity."; }
        finally { busy = false; }
    }

    private Task Preview() => Run(async () =>
    {
        review = await Service.PreviewExport(Job.Id, Plan, Artifacts, stop.Token);
    });

    private Task Check() => Run(async () =>
    {
        message = await Service.VerifyOwner(Job.Id, app, controller, stop.Token);
        await Changed.InvokeAsync();
    });

    private Task Download() => Run(async () =>
    {
        try
        {
            await using var module = await JS.InvokeAsync<IJSObjectReference>("import", "./" + Assets["Components/ExportReview.razor.js"]);
            using var stream = new DotNetStreamReference(new MemoryStream(Encoding.UTF8.GetBytes(review!.Body)));
            await module.InvokeVoidAsync("download", Path.GetFileName(review.Path), stream);
        }
        catch (JSException) { message = "Download unavailable. Reconnect or copy the manifest."; }
    });

    private Task Submit() => Run(async () =>
    {
        try
        {
            await Service.SubmitExport(Job.Id, Plan, review!.Digest, new(repository, branch, token), confirm, Previous?.Head);
            ResetReview();
            await Changed.InvokeAsync();
            message = "Submitted. Watch the branch status above.";
        }
        finally { ClearConfirmation(); }
    });

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        stop.Dispose();
    }
}
