using Microsoft.EntityFrameworkCore;

namespace Manager;

// Only transitions made by the workers count. Discarding an unstarted operation
// also returns the cluster to Complete, but never from an active worker state.
internal static class ActivityNotifications
{
    internal static string? Description(string code) => code switch
    {
        "activity.deployment.completed" => "Cluster deployment completed",
        "activity.deployment.paused" => "Cluster deployment paused",
        "activity.maintenance.completed" => "Maintenance completed",
        "activity.maintenance.paused" => "Maintenance paused",
        "activity.maintenance.configured" => "Machine configuration completed",
        "activity.maintenance.config-paused" => "Machine configuration paused",
        "activity.upgrade.completed" => "Talos upgrade completed",
        "activity.upgrade.paused" => "Talos upgrade paused",
        "activity.upgrade.rolled-back" => "Talos rollback completed",
        "activity.upgrade.rollback-paused" => "Talos rollback paused",
        "activity.teardown.completed" => "Teardown completed for recorded VMs",
        "activity.teardown.paused" => "Teardown paused",
        "activity.integration.installed" => "Integration installation completed",
        "activity.integration.paused" => "Integration installation paused",
        "activity.gitops.installed" => "GitOps sync configuration installed",
        "activity.gitops.paused" => "GitOps sync configuration paused",
        "activity.snapshot.verified" => "etcd snapshot verified",
        "activity.snapshot.unverified" => "etcd snapshot failed or was interrupted",
        _ => null
    };

    // The view exposes only enabled categories. Existing alert settings lack these
    // keys, so upgrading a database cannot subscribe a destination to new events.
    internal static Task Initialize(Store db) => db.Database.ExecuteSqlRawAsync("""
        CREATE VIEW IF NOT EXISTS ActivitySubscriptions AS
            SELECT 'activity.deployment.' AS Prefix FROM NotificationSettings WHERE json_extract(Settings,'$.ActivityDeployments')=1
            UNION ALL SELECT 'activity.maintenance.' FROM NotificationSettings WHERE json_extract(Settings,'$.ActivityMaintenance')=1
            UNION ALL SELECT 'activity.upgrade.' FROM NotificationSettings WHERE json_extract(Settings,'$.ActivityUpgrades')=1
            UNION ALL SELECT 'activity.teardown.' FROM NotificationSettings WHERE json_extract(Settings,'$.ActivityTeardown')=1
            UNION ALL SELECT 'activity.integration.' FROM NotificationSettings WHERE json_extract(Settings,'$.ActivityIntegrations')=1
            UNION ALL SELECT 'activity.gitops.' FROM NotificationSettings WHERE json_extract(Settings,'$.ActivityGitOps')=1
            UNION ALL SELECT 'activity.snapshot.' FROM NotificationSettings WHERE json_extract(Settings,'$.ActivitySnapshots')=1;

        CREATE TRIGGER IF NOT EXISTS ActivityJob AFTER UPDATE OF Status ON Jobs WHEN OLD.Status <> NEW.Status BEGIN
            INSERT INTO Notifications(JobId,Code,Summary,Opened,Resolved)
            SELECT NEW.Id, Code, '', unixepoch(), unixepoch() FROM (
                SELECT CASE
                    WHEN OLD.Status='Running' AND NEW.Status='Complete' THEN 'activity.deployment.completed'
                    WHEN OLD.Status IN ('Queued','Running') AND NEW.Status='Paused' THEN 'activity.deployment.paused'
                    WHEN OLD.Status='Maintaining' AND NEW.Status='Complete' THEN 'activity.maintenance.completed'
                    WHEN NEW.Status='Maintenance paused' THEN 'activity.maintenance.paused'
                    WHEN OLD.Status='Configuring' AND NEW.Status='Complete' THEN 'activity.maintenance.configured'
                    WHEN NEW.Status='Config paused' THEN 'activity.maintenance.config-paused'
                    WHEN OLD.Status='Upgrading' AND NEW.Status='Complete' THEN 'activity.upgrade.completed'
                    WHEN OLD.Status IN ('Upgrade queued','Upgrading','Stopping upgrade') AND NEW.Status='Upgrade paused' THEN 'activity.upgrade.paused'
                    WHEN OLD.Status='Rolling back' AND NEW.Status='Complete' THEN 'activity.upgrade.rolled-back'
                    WHEN NEW.Status='Rollback paused' THEN 'activity.upgrade.rollback-paused'
                    WHEN OLD.Status='Destroying' AND NEW.Status='Destroyed' THEN 'activity.teardown.completed'
                    WHEN NEW.Status='Teardown paused' THEN 'activity.teardown.paused'
                END AS Code
            ) JOIN ActivitySubscriptions ON Code GLOB Prefix || '*';
        END;

        CREATE TRIGGER IF NOT EXISTS ActivityIntegration AFTER UPDATE OF Status ON Integrations
        WHEN OLD.Status='Running' AND NEW.Status IN ('Installed','Paused') BEGIN
            INSERT INTO Notifications(JobId,Code,Summary,Opened,Resolved)
            SELECT NEW.JobId, Prefix || CASE NEW.Status WHEN 'Installed' THEN 'installed' ELSE 'paused' END,
                '', unixepoch(), unixepoch()
            FROM ActivitySubscriptions WHERE Prefix=CASE
                WHEN NEW.App IN ('argo-sync','flux-sync') THEN 'activity.gitops.'
                ELSE 'activity.integration.' END;
        END;

        CREATE TRIGGER IF NOT EXISTS ActivitySnapshot AFTER UPDATE OF Result ON EtcdCopies
        WHEN OLD.Result='Running' AND (NEW.Result='Verified' OR NEW.Result LIKE 'Failed or interrupted%') BEGIN
            INSERT INTO Notifications(JobId,Code,Summary,Opened,Resolved)
            SELECT NEW.JobId, Prefix || CASE NEW.Result WHEN 'Verified' THEN 'verified' ELSE 'unverified' END,
                '', unixepoch(), unixepoch()
            FROM ActivitySubscriptions WHERE Prefix='activity.snapshot.';
        END;

        CREATE TRIGGER IF NOT EXISTS QueueActivity AFTER INSERT ON Notifications
        WHEN NEW.Code GLOB 'activity.*' AND NEW.Resolved IS NOT NULL BEGIN
            INSERT INTO WebhookQueue(AlertId,Event,NextAttempt)
            SELECT NEW.Id,'activity',NEW.Opened FROM NotificationSettings WHERE Endpoint IS NOT NULL;
        END;

        CREATE TRIGGER IF NOT EXISTS CancelActivity AFTER UPDATE OF Settings ON NotificationSettings BEGIN
            UPDATE WebhookQueue SET State='Cancelled' WHERE Event='activity' AND State='Pending'
                AND NOT EXISTS (SELECT 1 FROM Notifications n JOIN ActivitySubscriptions a
                    ON n.Code GLOB a.Prefix || '*' WHERE n.Id=WebhookQueue.AlertId);
        END;
        """);
}
