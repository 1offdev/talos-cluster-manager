using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace Manager;

public partial class ConsoleService
{
    internal async Task<Dictionary<string, string>> VerifiedOwners(int id)
    {
        await using var db = await Authorized();
        return await GitOwnership.Owners(db, id);
    }

    internal async Task<string> VerifyOwner(int id, string app, string controller, CancellationToken ct)
    {
        await using var db = await Authorized();
        var addon = AddOn.Get(app);
        if (!GitExport.Supports(app) || controller is not ("flux" or "argo"))
            throw new SafeError("Choose an exportable integration and its GitOps controller.");
        var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == id, ct);
        if (job.Status != "Complete" || job.Plan.Imported || job.Kubeconfig == null)
            throw new SafeError("Choose a completed managed cluster with Kubernetes credentials.");
        await IntegrationWorker.RequireIdle(db, id);
        var dir = Directory.CreateDirectory(Path.Combine(scratch.Root, $"talos-job-owner-{Guid.NewGuid():N}")).FullName;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(35));
            var config = Path.Combine(dir, "kubeconfig");
            await File.WriteAllTextAsync(config, vault.Open("kubeconfig-" + id, job.Kubeconfig), deadline.Token);
            await GitOwnership.Verify(job.Plan, addon, controller, async (ns, targets) =>
            {
                string[] scope = ns == "" ? [] : ["-n", ns];
                var result = await machineTools.Run("kubectl", ["get", .. targets, .. scope, "--request-timeout=6s", "-o", "json"],
                    deadline.Token, new() { ["KUBECONFIG"] = config, ["HOME"] = dir }, dir, 9);
                if (result.Code != 0 || result.Output.Length is 0 or > 8_000_000)
                    throw new SafeError("Cannot read expected GitOps or integration resources. Check the bootstrap name, namespaces and API permissions.");
                return result.Output;
            });
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new SafeError("GitOps verification timed out. Check Kubernetes availability.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or KeyNotFoundException)
        {
            throw new SafeError("Unexpected GitOps resource format. Check controller compatibility and reconciliation.");
        }
        finally { Directory.Delete(dir, true); }

        await using var current = await Authorized();
        return await GitOwnership.Record(current, job, addon, controller, ct);
    }
}

// A point-in-time observation. Never adopt, annotate or patch a live resource.
internal static class GitOwnership
{
    internal static Task Initialize(Store db) => db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS GitOwnership (
            JobId INTEGER NOT NULL, App TEXT NOT NULL, Controller TEXT NOT NULL, Version TEXT NOT NULL,
            Verified INTEGER NOT NULL, PRIMARY KEY(JobId,App)
        )
        """);

    private record Evidence(string App, string Controller, long Verified);
    private static string Label(string controller, long verified) =>
        $"{AddOn.Get(controller).Label} · verified {DateTimeOffset.FromUnixTimeSeconds(verified):yyyy-MM-dd HH:mm:ss} UTC";

    internal static async Task<Dictionary<string, string>> Owners(Store db, int id)
    {
        var rows = await db.Database.SqlQuery<Evidence>($"""
            SELECT g.App, g.Controller, g.Verified FROM GitOwnership g
            JOIN Integrations i ON g.JobId=i.JobId AND i.App=g.App AND i.Version=g.Version
            WHERE g.JobId={id} AND i.Status='Installed' AND g.Controller IN ('argo','flux')
            """).ToArrayAsync();
        return rows.ToDictionary(r => r.App, r => Label(r.Controller, r.Verified));
    }

    internal static async Task<string> Record(Store db, Job job, AddOn app, string controller, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (!await db.Jobs.AnyAsync(j => j.Id == job.Id && j.Updated == job.Updated && j.Status == "Complete", ct))
            throw new SafeError("Cluster changed during verification. Check deployment status and try again.");
        await IntegrationWorker.RequireIdle(db, job.Id);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        // Keep historical direct-install messages and timestamps intact.
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO Integrations(JobId,App,Version,Status,Message,Changed)
            VALUES ({job.Id},{app.Id},{app.Version},'Installed','Observed through GitOps. No installation was run by the manager.',{now})
            ON CONFLICT(JobId,App) DO NOTHING
            """, ct);
        if (!await db.Database.SqlQuery<int>($"""
            SELECT JobId AS Value FROM Integrations WHERE JobId={job.Id} AND App={app.Id}
            AND Version={app.Version} AND Status='Installed'
            """).AnyAsync(ct))
            throw new SafeError("A paused installation or different recorded version needs review. No ownership change was saved.");
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO GitOwnership(JobId,App,Controller,Version,Verified)
            VALUES ({job.Id},{app.Id},{controller},{app.Version},{now})
            ON CONFLICT(JobId,App) DO UPDATE SET Controller=excluded.Controller,Version=excluded.Version,Verified=excluded.Verified
            """, ct);
        await Audit.Write(db, "admin", "Integration", $"Verified {AddOn.Get(controller).Label} ownership of {app.Label} {app.Version}", job.Id);
        await transaction.CommitAsync(ct);
        return Label(controller, now);
    }

    internal static async Task Verify(Plan plan, AddOn app, string controller, Func<string, string[], Task<string>> get)
    {
        var sync = AddOn.Get(controller + "-sync");
        var root = await get(sync.Namespace, IntegrationProbe.Targets(sync.Id, plan.Name));
        if (IntegrationProbe.Parse(sync.Id, plan, root).State != "Healthy")
            throw new SafeError("Wait for the bootstrap repository and controller to reconcile the current revision successfully.");
        using var bootstrap = JsonDocument.Parse(root);
        var flux = controller == "flux";
        var parent = Items(bootstrap.RootElement).Single(r => Text(r, "kind") == (flux ? "Kustomization" : "Application"));
        if (Text(parent, "metadata", "namespace") != sync.Namespace ||
            flux && (Text(parent, "spec", "sourceRef", "kind") != "GitRepository" ||
                Text(parent, "spec", "sourceRef", "name") != plan.Name + "-bootstrap" ||
                (Text(parent, "spec", "sourceRef", "namespace") ?? sync.Namespace) != sync.Namespace) || Field(parent, "spec", "kubeConfig").ValueKind == JsonValueKind.Object ||
            !flux && Text(parent, "spec", "destination", "server") != "https://kubernetes.default.svc")
            throw new SafeError("The bootstrap controller must target this cluster.");
        var targets = await get(app.Namespace, IntegrationProbe.Targets(app.Id, plan.Name));
        if (IntegrationProbe.Parse(app.Id, plan, targets).State != "Healthy")
            throw new SafeError("The expected integration resources are missing or unhealthy. Check rollout before verifying ownership.");
        using var workloads = JsonDocument.Parse(targets);
        var resources = Items(workloads.RootElement);
        if (GitExport.Raw(app))
        {
            foreach (var item in resources)
            {
                Tracked(parent, item, flux);
                if (Annotation(item, "tcm.io/integration-version") != app.Version)
                    throw new SafeError("The live manifest lacks the reviewed version marker. Reconcile the current export first.");
            }
            return;
        }

        var name = GitExport.Release(app);
        var (repo, chart) = GitExport.Source(app.Id);
        var git = repo.EndsWith(".git", StringComparison.Ordinal);
        var revision = GitExport.Revision(app);
        if (flux)
        {
            var kind = git ? "GitRepository" : "HelmRepository";
            using var documents = JsonDocument.Parse(await get(app.Namespace,
                [$"helmreleases.helm.toolkit.fluxcd.io/{name}", $"{kind.ToLowerInvariant()}.source.toolkit.fluxcd.io/{name}"]));
            var items = Items(documents.RootElement);
            var release = items.Single(i => Text(i, "kind") == "HelmRelease");
            var source = items.Single(i => Text(i, "kind") == kind);
            Tracked(parent, release, true);
            Tracked(parent, source, true);
            var spec = Field(release, "spec", "chart", "spec");
            var snapshot = Entries(release, "status", "history").FirstOrDefault();
            if (!Ready(release) || !Ready(source) || Text(source, "spec", "url") != repo ||
                items.Any(i => Text(i, "metadata", "name") != name || Text(i, "metadata", "namespace") != app.Namespace) ||
                Text(release, "spec", "releaseName") != name || Text(release, "spec", "targetNamespace") != app.Namespace ||
                Text(release, "spec", "storageNamespace") != app.Namespace || Field(release, "spec", "kubeConfig").ValueKind != JsonValueKind.Undefined ||
                Text(spec, "sourceRef", "kind") != kind || Text(spec, "sourceRef", "name") != name ||
                (Text(spec, "sourceRef", "namespace") ?? app.Namespace) != app.Namespace ||
                Text(spec, "chart") != (git ? "./" + chart : chart) ||
                (git ? Text(source, "spec", "ref", "tag") : Text(spec, "version")) != revision ||
                Text(snapshot, "status") != "deployed" || Text(snapshot, "name") != name ||
                Text(snapshot, "namespace") != app.Namespace || Text(snapshot, "chartVersion")?.TrimStart('v') != app.Version)
                throw new SafeError("Verify the Flux source, target namespace, pinned chart and deployed HelmRelease revision.");
            foreach (var item in resources)
                if (LabelOf(item, "helm.toolkit.fluxcd.io/name") is string helm && helm != name ||
                    LabelOf(item, "helm.toolkit.fluxcd.io/namespace") is string ns && ns != app.Namespace ||
                    Annotation(item, "meta.helm.sh/release-name") != name ||
                    Annotation(item, "meta.helm.sh/release-namespace") != app.Namespace ||
                    Annotation(item, "argocd.argoproj.io/tracking-id") != null || LabelOf(item, "kustomize.toolkit.fluxcd.io/name") != null)
                    throw new SafeError("A monitored resource lacks the expected Helm owner or has conflicting GitOps tracking.");
        }
        else
        {
            using var child = JsonDocument.Parse(await get(sync.Namespace, [$"applications.argoproj.io/{name}"]));
            var application = child.RootElement;
            Tracked(parent, application, false);
            var spec = Field(application, "spec");
            var at = Field(application, "status", "reconciledAt");
            if (Text(application, "metadata", "name") != name || Text(application, "metadata", "namespace") != sync.Namespace ||
                Text(spec, "destination", "server") != "https://kubernetes.default.svc" || Text(spec, "destination", "namespace") != app.Namespace ||
                Text(spec, "source", "repoURL") != repo || Text(spec, "source", "targetRevision") != revision ||
                Text(spec, "source", git ? "path" : "chart") != chart || Text(spec, "source", "helm", "releaseName") != name ||
                Text(application, "status", "health", "status") != "Healthy" || Text(application, "status", "sync", "status") != "Synced" ||
                !git && Text(application, "status", "sync", "revision") != revision ||
                at.ValueKind != JsonValueKind.String || !at.TryGetDateTimeOffset(out var checkedAt) ||
                checkedAt < DateTimeOffset.UtcNow.AddMinutes(-10) || checkedAt > DateTimeOffset.UtcNow.AddMinutes(1))
                throw new SafeError("Verify the Argo CD child Application, chart version, destination and current sync health.");
            foreach (var item in resources) Tracked(application, item, false);
        }
    }

    private static bool Ready(JsonElement item) =>
        Field(item, "spec", "suspend").ValueKind != JsonValueKind.True &&
        Field(item, "metadata", "generation").GetInt64() == Field(item, "status", "observedGeneration").GetInt64() &&
        Entries(item, "status", "conditions").Any(c => Text(c, "type") == "Ready" && Text(c, "status") == "True");

    // Match both sides of the relationship. An instance label alone is often left behind by Helm.
    private static void Tracked(JsonElement owner, JsonElement item, bool flux)
    {
        var name = Text(item, "metadata", "name");
        var ns = Text(item, "metadata", "namespace") ?? "";
        var api = Text(item, "apiVersion") ?? "";
        var group = api.Contains('/') ? api.Split('/')[0] : "";
        var kind = Text(item, "kind");
        var expected = Text(owner, "metadata", "name");
        var argo = Annotation(item, "argocd.argoproj.io/tracking-id");
        var kustomize = LabelOf(item, "kustomize.toolkit.fluxcd.io/name");
        if (name == null || kind == null || expected == null || Text(item, "metadata", "deletionTimestamp") != null ||
            LabelOf(item, "helm.toolkit.fluxcd.io/name") != null || Annotation(item, "meta.helm.sh/release-name") != null)
            throw new SafeError("A monitored object has an unexpected identity, Helm owner or deletion in progress.");
        var tracked = flux
            ? argo == null && kustomize == expected &&
                LabelOf(item, "kustomize.toolkit.fluxcd.io/namespace") == Text(owner, "metadata", "namespace") &&
                Entries(owner, "status", "inventory", "entries").Any(e => Text(e, "id") == $"{ns}_{name}_{group}_{kind}")
            : kustomize == null && (argo != null ? argo == $"{expected}:{group}/{kind}:{ns}/{name}" :
                LabelOf(item, "app.kubernetes.io/instance") == expected) &&
                Entries(owner, "status", "resources").Any(r => Text(r, "name") == name && Text(r, "kind") == kind &&
                    (Text(r, "group") ?? "") == group && (Text(r, "namespace") ?? "") == ns && Text(r, "status") == "Synced");
        if (!tracked) throw new SafeError("Controller inventory and resource tracking do not agree. Check the bootstrap path and competing owners.");
    }

    private static JsonElement Field(JsonElement value, params string[] path)
    {
        foreach (var key in path)
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(key, out value)) return default;
        return value;
    }

    private static string? Text(JsonElement item, params string[] path) =>
        Field(item, path) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
    private static string? Annotation(JsonElement item, string key) => Text(item, "metadata", "annotations", key);
    private static string? LabelOf(JsonElement item, string key) => Text(item, "metadata", "labels", key);
    private static JsonElement[] Items(JsonElement root) => root.TryGetProperty("items", out _) ? Entries(root, "items") : [root];
    private static JsonElement[] Entries(JsonElement item, params string[] path) =>
        Field(item, path) is { ValueKind: JsonValueKind.Array } list ? list.EnumerateArray().ToArray() : [];
}
