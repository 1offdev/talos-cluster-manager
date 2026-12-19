using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Manager;

internal sealed record WorkerPolicy(string Pool, int Ceiling, int Cooldown, string Revision,
    string Template, long CheckedAt, string State, string? Candidate, string? LastPod, long LastQueue)
{
    internal static Task Initialize(Store db) => db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS WorkerPolicies (
            JobId INTEGER NOT NULL, Pool TEXT NOT NULL, Ceiling INTEGER NOT NULL, Cooldown INTEGER NOT NULL,
            Revision TEXT NOT NULL, Template TEXT NOT NULL, CheckedAt INTEGER NOT NULL DEFAULT 0,
            State TEXT NOT NULL, Candidate TEXT, LastPod TEXT, LastQueue INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY(JobId,Pool), FOREIGN KEY(JobId) REFERENCES Jobs(Id) ON DELETE CASCADE);
        CREATE TRIGGER IF NOT EXISTS WorkerPolicyScaleIn AFTER UPDATE OF Resources ON Jobs
        WHEN NEW.Resources<>OLD.Resources AND json_array_length(NEW.Resources)<json_array_length(OLD.Resources)
        BEGIN
            INSERT INTO AuditEvents(Stamp,Actor,Category,Action,JobId)
                SELECT unixepoch(),'system:autoscaler','Lifecycle','Disabled scale-out after worker removal · ' ||
                    CASE WHEN Pool='' THEN 'Default workers' ELSE 'Group ' || Pool END,NEW.Id
                FROM WorkerPolicies WHERE JobId=NEW.Id AND Pool IN (
                    SELECT coalesce(json_extract(value,'$.Group'),'') FROM json_each(OLD.Resources)
                    WHERE json_extract(value,'$.Control')=0 AND json_extract(value,'$.Name') NOT IN
                        (SELECT json_extract(value,'$.Name') FROM json_each(NEW.Resources)));
            DELETE FROM WorkerPolicies WHERE JobId=NEW.Id AND Pool IN (
                SELECT coalesce(json_extract(value,'$.Group'),'') FROM json_each(OLD.Resources)
                WHERE json_extract(value,'$.Control')=0 AND json_extract(value,'$.Name') NOT IN
                    (SELECT json_extract(value,'$.Name') FROM json_each(NEW.Resources)));
        END;
        CREATE TRIGGER IF NOT EXISTS DropWorkerPolicies AFTER UPDATE OF Status ON Jobs WHEN NEW.Status='Destroyed'
        BEGIN DELETE FROM WorkerPolicies WHERE JobId=NEW.Id; END;
        """);

    internal static Task<WorkerPolicy[]> Read(Store db, int id, CancellationToken ct) =>
        db.Database.SqlQuery<WorkerPolicy>($"""
            SELECT Pool,Ceiling,Cooldown,Revision,Template,CheckedAt,State,Candidate,LastPod,LastQueue
            FROM WorkerPolicies WHERE JobId={id} ORDER BY Pool
            """).ToArrayAsync(ct);

    internal static IEnumerable<WorkerGroup> Eligible(Plan plan)
    {
        if (plan.WorkerCount > 0)
            yield return new("", plan.WorkerCount, plan.WorkerCpu, plan.WorkerRam, plan.Disk);
        var groups = plan.Groups ?? [];
        foreach (var group in groups)
        {
            if (!group.SeparateHosts && groups.Count(g => g.EffectiveLabels()["workload"] == group.EffectiveLabels()["workload"]) == 1)
                yield return group;
        }
    }

    internal static string Label(string pool) => pool == "" ? "Default workers" : $"Group {pool}";
    internal static string Shape(Plan plan, WorkerGroup group) =>
        JsonSerializer.Serialize(new { Group = group with { Count = 0 }, plan.VCenter, plan.Target().Placement });

    internal static async Task Enable(Store db, Job reviewed, string pool, int ceiling, int cooldown,
        string confirmation, string actor, CancellationToken ct)
    {
        var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == reviewed.Id, ct);
        if (job.Status != "Complete" || job.Updated != reviewed.Updated || job.Intent != reviewed.Intent ||
            job.Resources != reviewed.Resources || confirmation != job.Name)
            throw new SafeError("Review the current cluster and enter its exact name.");
        UpgradeIntent.Validate(job);
        var plan = job.Plan;
        var group = Eligible(plan).SingleOrDefault(g => g.Name == pool);
        if (group == null || job.Secrets == null || ceiling is < 1 or > 24 || ceiling <= group.Count ||
            ceiling - group.Count + job.Nodes.Length > 25 ||
            cooldown is < 5 or > 1440)
            throw new SafeError("Choose a current group, a higher limit within 25 cluster VMs and a cooldown from 5 to 1440 minutes.");
        var revision = Guid.NewGuid().ToString("N");
        var inserted = await db.Database.ExecuteSqlAsync($"""
            INSERT INTO WorkerPolicies (JobId,Pool,Ceiling,Cooldown,Revision,Template,State)
            VALUES ({job.Id},{pool},{ceiling},{cooldown},{revision},{Shape(plan, group)},'Waiting for first check')
            ON CONFLICT (JobId,Pool) DO NOTHING
            """, ct);
        if (inserted != 1) throw new SafeError("This group already has a policy. Disable it before changing the limit.");
        await Audit.Write(db, actor, "Approval", $"Enabled automatic scale-out · {Label(pool)} · maximum {ceiling} workers · {cooldown} minutes", job.Id);
    }
}

public partial class ConsoleService
{
    internal async Task<WorkerPolicy[]> WorkerPolicies(int id, CancellationToken ct)
    {
        await using var db = await Authorized();
        return await WorkerPolicy.Read(db, id, ct);
    }

    internal async Task SetWorkerPolicy(Job reviewed, string pool, int ceiling, int cooldown, string confirmation,
        string? disableRevision, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var user = await Principal();
        if (!sessions.Valid(user)) throw new SafeError("An active administrator session is required.");
        var actor = user.Identity!.Name!;
        if (disableRevision == null)
        {
            if (!Toolchain.Current.Ready) throw new SafeError("Verify the manager tools before enabling scaling.");
            await WorkerPolicy.Enable(db, reviewed, pool, ceiling, cooldown, confirmation, actor, ct);
        }
        else
        {
            if (await db.Database.ExecuteSqlAsync($"""
                DELETE FROM WorkerPolicies WHERE JobId={reviewed.Id} AND Pool={pool} AND Revision={disableRevision}
                """, ct) != 1) throw new SafeError("Policy changed. Review the latest settings.");
            await Audit.Write(db, actor, "Approval", $"Disabled automatic scale-out · {WorkerPolicy.Label(pool)}", reviewed.Id);
        }
        await tx.CommitAsync(ct);
    }
}
