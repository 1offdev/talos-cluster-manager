using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;

namespace Manager;

internal sealed class OvaUpload(string? cache = null, ArtifactStore? store = null)
{
    private readonly ArtifactStore? artifacts = store;
    private readonly string? directory = cache;
    private readonly SemaphoreSlim slot = new(1);

    internal static bool Eligible(Job job) => job.Step == ImageFactory.Step &&
        job.Status is "Paused" or "Maintenance paused" && !job.Plan.Imported;

    internal static async Task<IResult> Handle(int id, HttpContext context, OvaUpload uploads,
        Sessions sessions, Store db, IAntiforgery csrf, CancellationToken ct)
    {
        var request = context.Request;
        if (!sessions.Valid(context.User) || request.ContentType != "application/octet-stream" ||
            !await csrf.IsRequestValidAsync(context)) return Results.Forbid();

        var job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == id, ct);
        if (job == null || !Eligible(job)) return Results.Conflict();
        var release = Release.Get(job.Plan.TalosVersion);
        if (request.ContentLength != release.Size) return Results.BadRequest();

        // Raise the limit only for this authenticated, exact-size, raw file transfer.
        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } body)
            body.MaxRequestBodySize = release.Size;
        if (!await uploads.slot.WaitAsync(0, ct)) return Results.StatusCode(429);
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(TimeSpan.FromMinutes(15));
            if (uploads.artifacts != null)
                await uploads.artifacts.Import(ArtifactCatalog.Get("ova-" + release.Version), request.Body, release.Size, limit.Token);
            else await ImageFactory.Import(request.Body, release, limit.Token, uploads.directory);
            await Audit.Write(db, "admin", "Deployment", $"Verified and cached VMware OVA for Talos {release.Version}", id);
            return Results.NoContent();
        }
        catch (SafeError error) { return Results.UnprocessableEntity(new { error = error.Message }); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return Results.StatusCode(408); }
        finally { uploads.slot.Release(); }
    }
}
