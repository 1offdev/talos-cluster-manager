namespace Manager;

public record MaintenanceWindow(DateTime Start, DateTime End)
{
    public static MaintenanceWindow Create(DateTime? start, int minutes)
    {
        var now = DateTime.UtcNow;
        if (!start.HasValue || start <= now || start > now.AddDays(90) || minutes is < 5 or > 1440)
            throw new SafeError("Select a future UTC start within 90 days and allow 5–1440 minutes to start.");
        var utc = DateTime.SpecifyKind(start.Value, DateTimeKind.Utc);
        return new(utc, utc.AddMinutes(minutes));
    }
}

public partial class ConsoleService
{
    private async Task Schedule(Job job, MaintenanceWindow? window)
    {
        if (window != null)
        {
            if (!sessions.Valid(await Principal())) throw new SafeError("Only the administrator can schedule future operations.");
            window = MaintenanceWindow.Create(window.Start, (int)(window.End - window.Start).TotalMinutes);
            job.Step = $"Start between {window.Start:u} and {window.End:u}";
            job.Record(job.Step);
        }
        job.Plan = job.Plan with { Window = window };
    }
}
