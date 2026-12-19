using Microsoft.AspNetCore.Components;

namespace Manager.Components;

public partial class WorkerAutoscaling : IAsyncDisposable
{
    [Parameter, EditorRequired] public Job Job { get; set; } = default!;
    private readonly CancellationTokenSource stop = new();
    private WorkerPolicy[]? policies;
    private WorkerGroup[] Available => WorkerPolicy.Eligible(Job.Plan)
        .Where(g => policies?.Any(p => p.Pool == g.Name) != true).ToArray();
    private WorkerGroup? Selected => Available.SingleOrDefault(g => g.Name == pool);
    private bool editing, busy;
    private int ceiling, cooldown;
    private string pool = "", confirmation = "";
    private string? error, notice;
    private DateTime refreshAt;
    private DateTime reviewedAt;

    protected override async Task OnParametersSetAsync()
    {
        if (editing && Job.Updated != reviewedAt) Cancel();
        if (busy || DateTime.UtcNow < refreshAt) return;
        busy = true;
        try { await Refresh(); }
        finally { busy = false; }
    }

    private async Task Refresh()
    {
        refreshAt = DateTime.UtcNow.AddSeconds(15);
        try
        {
            policies = await Service.WorkerPolicies(Job.Id, stop.Token);
            if (editing && Selected == null) Cancel();
            if (!editing) error = null;
        }
        catch (Exception)
        {
            policies = null;
            editing = false;
            error = "Cannot read automatic scale-out policies. Check administrator access.";
        }
    }

    private void Begin()
    {
        editing = true;
        reviewedAt = Job.Updated;
        pool = Available.First().Name;
        cooldown = 15;
        notice = null;
        ResetLimit();
    }

    private void ResetLimit()
    {
        ceiling = (Selected?.Count ?? 0) + 1;
        ClearConfirmation();
    }

    private void ClearConfirmation() => confirmation = "";

    private void Cancel()
    {
        editing = false;
        error = null;
        ClearConfirmation();
    }

    private async Task Save(WorkerPolicy? disable)
    {
        if (busy) return;
        busy = true;
        notice = error = null;
        try
        {
            await Service.SetWorkerPolicy(Job, disable?.Pool ?? pool, ceiling, cooldown, confirmation, disable?.Revision, stop.Token);
            Cancel();
            notice = disable == null ? "Automatic scale-out enabled." : "Automatic scale-out disabled. Existing VMs are unchanged.";
            await Refresh();
        }
        catch (Exception ex) { error = ex is SafeError ? ex.Message : "Cannot confirm policy change. Check the policy list and audit log."; }
        finally { busy = false; }
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        stop.Dispose();
    }
}
