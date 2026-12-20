using Microsoft.AspNetCore.Components;

namespace Manager.Components;

public partial class Dashboard : IAsyncDisposable
{
    [Inject] private ConsoleService Service { get; set; } = null!;
    private enum View { Connection, Create, Status, Clusters, Machines, Vips, Recovery, Review, GitOps }
    [Parameter] public int InitialJob { get; set; }
    [Parameter] public string? InitialView { get; set; }
    private View view;

    private void OpenView(string? name)
    {
        if (saved == null || !Enum.TryParse<View>(name, out var target)) return;
        adding = false;
        if (target is View.Connection or View.Create or View.Clusters or View.Machines or View.Review or View.Recovery or View.Vips or View.GitOps)
            view = target;
    }

    private Task FromGuide(string name) => InvokeAsync(async () =>
    {
        if (stop.IsCancellationRequested) return;
        if (name == "Connection") await EditEndpoint();
        else OpenView(name);
        StateHasChanged();
    });

    private void ChangeDeployment(ChangeEventArgs args)
    {
        if (int.TryParse(args.Value?.ToString(), out var id) && jobs.Any(j => j.Id == id)) Select(id);
    }

    private Connection? saved;
    private string[] endpoints = [];
    private bool adding;
    private async Task EditEndpoint()
    {
        if (view == View.Status && Active?.Plan.VCenter is { } endpoint && endpoints.Contains(endpoint))
            saved = await Service.SelectEndpoint(endpoint);
        adding = false;
        view = View.Connection;
    }
    private async Task ChooseEndpoint(ChangeEventArgs e)
    {
        try
        {
            saved = await Service.SelectEndpoint(e.Value!.ToString()!);
            selected = 0;
            if (view != View.Connection) view = View.Clusters;
        }
        catch { readError = "Could not select this vCenter. Reload the saved connections."; }
    }
    private bool lostKeys;
    private Job[] jobs = [];
    private Job? Active => jobs.FirstOrDefault(job => job.Id == selected);
    private int selected;
    private string[] addresses = [];
    private VipEntry[] Entries => VipPool.Resolve(addresses, jobs, samples);
    private int Unchecked => jobs.Count(j => j.Status == "Complete" &&
        samples.GetValueOrDefault(j.Id) is not { Stale: false, Reported: not null });
    private readonly Dictionary<int, Readiness> samples = new();
    private readonly HashSet<int> pending = new();
    private string Heading => view switch
    {
        View.Recovery => "Recovery",
        View.Review => "Fleet health",
        View.GitOps => "GitOps",
        View.Vips => "VIP pool",
        View.Create => "Create cluster",
        View.Clusters => "Clusters",
        View.Machines => "Machines",
        _ => "Deployment details"
    };

    private readonly Dictionary<int, DateTime> inventoryChecks = new();
    private readonly HashSet<int> failedChecks = new();

    private async Task CheckInventory(int id, CancellationToken token)
    {
        inventoryChecks[id] = DateTime.UtcNow;
        try
        {
            await Service.ReconcileNodes(id, token);
            failedChecks.Remove(id);
        }
        catch (Exception) { if (!token.IsCancellationRequested) failedChecks.Add(id); }
    }

    private void SampleCompleted()
    {
        foreach (var job in jobs.Where(j => j.Status == "Complete" && j.HasKubeconfig))
        {
            if (DateTime.UtcNow - inventoryChecks.GetValueOrDefault(job.Id) > TimeSpan.FromMinutes(1))
                _ = CheckInventory(job.Id, stop.Token);
            if (samples.TryGetValue(job.Id, out var last) && DateTime.UtcNow - last.Checked < TimeSpan.FromSeconds(15))
                continue;
            if (pending.Add(job.Id)) _ = Sample(job.Id, stop.Token);
        }
    }

    private async Task Sample(int id, CancellationToken ct)
    {
        try
        {
            var sample = await Service.ReadinessFor(id, ct);
            if (sample != null && !ct.IsCancellationRequested && jobs.Any(j => j.Id == id && j.Status == "Complete"))
            {
                samples[id] = sample;
                StateHasChanged();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!ct.IsCancellationRequested)
            {
                samples[id] = new(DateTime.UtcNow, "Unavailable", new(), null);
                StateHasChanged();
            }
        }
        finally { pending.Remove(id); }
    }
    private int interval => jobs.Any(job => BackgroundActivity.ActiveStates.Contains(job.Status)) ? 2 : 5;
    private DateTime checkedAt;
    private DateTime lastAttempt;
    private bool loaded;
    private string? readError;
    private readonly CancellationTokenSource stop = new();
    private int request;

    protected override async Task OnInitializedAsync()
    {
        try
        {
            try { saved = await Service.Saved(); endpoints = await Service.Endpoints(); }
            catch (System.Security.Cryptography.CryptographicException) { lostKeys = true; }
            await Refresh();
            selected = saved == null ? 0 : jobs.Any(j => j.Id == InitialJob) ? InitialJob :
                jobs.FirstOrDefault(j => j.Status != "Destroyed")?.Id ?? 0;
            Back();
            OpenView(InitialView);
            loaded = true;
        }
        catch (Exception)
        {
            readError = "Could not load the saved vCenter connection.";
        }
    }

    private ElementReference workspace;
    private (View View, int Job)? rendered;

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (loaded)
        {
            Help.OpenView = FromGuide;
            Help.Connection(saved != null);
            if (view is not (View.Status or View.Create))
                Help.Set(view switch
                {
                    View.Connection => "vcenter", View.Machines => "machines", View.Vips => "vip",
                    View.Recovery => "recovery", View.Review => "fleet", View.GitOps => "gitops", _ => "create"
                });
            var page = (view, selected);
            var changed = rendered.HasValue && rendered.Value != page;
            rendered = page;
            if (changed)
            {
                try { await workspace.FocusAsync(); }
                catch (Microsoft.JSInterop.JSDisconnectedException) { return; }
            }
        }
        if (!firstRender) return;
        var token = stop.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), token);
                if (view == View.Connection || !loaded || DateTime.UtcNow < lastAttempt.AddSeconds(interval)) continue;
                await Refresh();
                if (!token.IsCancellationRequested) StateHasChanged();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task Refresh()
    {
        int current = ++request;
        lastAttempt = DateTime.UtcNow;
        try
        {
            var result = await Service.Jobs();
            var pool = await Service.VipAddresses();
            if (current != request) return;
            addresses = pool;
            jobs = result.OrderByDescending(job => job.Id).ToArray();
            readError = null;
            checkedAt = DateTime.UtcNow;
            foreach (var id in samples.Keys.Where(id => !jobs.Any(j => j.Id == id && j.Status == "Complete")).ToArray())
                samples.Remove(id);
            SampleCompleted();
        }
        catch (Exception)
        {
            if (current == request) readError = "Could not refresh deployments. Displayed status may be stale.";
        }
    }

    private void Back() => view = saved is null ? View.Connection : selected == 0 ? View.Create : View.Status;

    private async Task Saved()
    {
        saved = await Service.Saved();
        endpoints = await Service.Endpoints();
        if (adding) selected = 0;
        adding = lostKeys = false;
        await Refresh();
        Back();
    }

    private async Task Deployed(int id)
    {
        Select(id);
        await Refresh();
    }

    private void Select(int id)
    {
        if (saved != null) (selected, view) = (id, View.Status);
    }

    public async ValueTask DisposeAsync()
    {
        if (Help.OpenView == FromGuide) Help.OpenView = null;
        await stop.CancelAsync();
        stop.Dispose();
    }
}
