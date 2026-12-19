using System.Text.Json;
using System.Text.RegularExpressions;

namespace Manager;

internal sealed record SetupScripts(string Govc, string Powercli);

internal sealed partial class VCenterSetup
{
    // Only the reviewed inventory crosses this boundary. Never serialize a Connection, form, CA or Apply ticket.
    internal async Task<SetupScripts> Scripts(SetupPlan plan, CleanupPlan? cleanup = null, bool readOnlyReview = false)
    {
        var parent = plan.Request.Parent;
        var paths = await ContainerPaths([parent.Folder, parent.Pool]);
        if (paths[parent.Folder] != plan.Labels[2] || cleanup != null && paths[parent.Pool] != cleanup.PoolPath)
            throw new SafeError("Parent paths changed. Refresh inventory and review again.");
        var endpoint = new Uri(privileged.Url);
        if (endpoint.Scheme != "https" || endpoint.UserInfo != "" || endpoint.Query != "" || endpoint.Fragment != "")
            throw new SafeError("Use a verified HTTPS vCenter origin for export.");
        var labels = plan.Labels.ToArray();
        labels[4] = Regex.Replace(labels[4], @" \(\d+ GiB free\)$", "");
        var json = JsonSerializer.Serialize(new
        {
            endpoint = endpoint.GetLeftPart(UriPartial.Authority),
            layout = plan with { Labels = labels },
            roles = Roles,
            poolPath = paths[parent.Pool],
            cleanup = cleanup?.Items,
            readOnlyReview
        }, JsonSerializerOptions.Web);
        return new(GovcExport.Render(json), PowerCliExport.Render(json));
    }

    // An export failure must not turn a successful attended review into an instruction to retry a mutation.
    internal async Task<(SetupScripts? Scripts, string? Error)> TryScripts(SetupPlan plan, CleanupPlan? cleanup = null)
    {
        try { return (await Scripts(plan, cleanup), null); }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            return (null, "Scripts unavailable. Recheck the inventory paths and visibility of both parents before exporting.");
        }
    }

    internal async Task<EnvironmentProfile[]> VerifyExisting(SetupRequest request)
    {
        var identity = privileged.Username.Split('@');
        if (identity.Length != 2 || !identity[0].Equals(request.Account, StringComparison.OrdinalIgnoreCase))
            throw new SafeError("Sign in with the service account in svc-name@domain format.");
        ValidateReadOnlyRequest(request, identity[1]);
        var plan = await InspectLayout(request, identity[1], LayoutCheck.Verify);
        if (plan.Root == null) throw new SafeError("Managed folder missing or inaccessible. Check the parent folder and read permissions.");
        var profiles = new List<EnvironmentProfile>();
        foreach (var target in plan.Targets)
        {
            if (target.Folder == null || target.Pool == null)
                throw new SafeError($"Missing or inaccessible folder or pool for {target.Name}. Check the selected parents and permissions.");
            profiles.Add(Profile(target.Name, request.Parent, target.Folder, target.Pool));
        }
        return await VerifyProfiles(privileged, request.Parent, profiles);
    }

    private static EnvironmentProfile Profile(string name, Placement parent, string folder, string pool) =>
        new(name, parent with { Folder = folder, Pool = pool }, 2, 4, 4, 8, 50);

    private async Task<EnvironmentProfile[]> VerifyProfiles(Connection service, Placement parent, List<EnvironmentProfile> profiles)
    {
        var inventory = await vm.Discover(service, parent, ct);
        var limited = new Govc(tools, service, ct);
        foreach (var profile in profiles)
        {
            profile.Validate(inventory);
            await Vmware.VerifySetupPrivileges(limited, profile.Placement);
        }
        return profiles.ToArray();
    }
}
