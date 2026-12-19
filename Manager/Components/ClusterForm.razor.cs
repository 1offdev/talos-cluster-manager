using Microsoft.AspNetCore.Components;

namespace Manager.Components;

public partial class ClusterForm
{
    [Inject] private ConsoleService Service { get; set; } = null!;
    [Parameter, EditorRequired] public string Endpoint { get; set; } = "";
    [Parameter] public EventCallback<int> OnDeployed { get; set; }

    [Parameter, EditorRequired] public VipEntry[] Entries { get; set; } = [];
    [Parameter] public int Unchecked { get; set; }
    [Parameter] public EventCallback PoolChanged { get; set; }
    private bool showPool, acceptCilium;
    private string cilium = "";
    private string talos = TalosEngine.Version, kubernetes = TalosEngine.Kubernetes, labels = "", gateway = "", f5 = "";
    private bool Available => Entries.Any(e => e.Address == vip && e.Available);

    protected override void OnParametersSet()
    {
        if (busy != null) return;
        bool Lost(string address) => address != "" && !Entries.Any(e => e.Address == address && e.Available);
        if (Lost(gateway) || Lost(f5))
        {
            Edit();
            if (Lost(gateway)) gateway = "";
            if (Lost(f5)) f5 = "";
            error = "An optional address became unavailable. Review Gateway and F5 reservations.";
        }
        if (vip != "" && !Available)
        {
            Edit();
            vip = "";
            error = "The selected VIP is no longer available. Choose another address.";
        }
    }

    private string name = $"talos-{Guid.NewGuid():N}"[..12], vip = "";
    private int cpCpu = 2, cpRam = 4, workerCpu = 4, workerRam = 8, disk = 50;
    private string dc = "", compute = "", pool = "", store = "", network = "", folder = "";
    private Inventory? inventory;
    private Plan? review;
    private string folderName = "";
    private string ClusterFolderName => string.IsNullOrWhiteSpace(folderName) ? name.Trim() : folderName.Trim();
    private bool acceptOccupied;
    private string? error, busy;
    private bool Resolved => Available && PlacementReady;

    private Job[] sources = [];
    private int source;
    private string? templateMessage;

    protected override async Task OnInitializedAsync()
    {
        await Refresh();
        try { sources = (await Service.Jobs()).Where(j => !j.Plan.Imported && (j.Plan.VCenter == null || j.Plan.VCenter == Endpoint)).ToArray(); }
        catch { templateMessage = "Could not load cluster list. Refresh the page to retry."; }
    }

    private async Task LoadTemplate(Microsoft.AspNetCore.Components.Forms.IBrowserFile? file)
    {
        if (busy != null) return;
        busy = "Checking template…";
        templateMessage = error = null;
        try
        {
            string yaml;
            if (file == null)
                yaml = ClusterTemplate.From(sources.Single(j => j.Id == source).Plan).Export();
            else
            {
                await using var input = file.OpenReadStream(32768);
                using var reader = new StreamReader(input);
                yaml = await reader.ReadToEndAsync();
            }
            var template = ClusterTemplate.Parse(yaml);
            if (template.VCenter != null && template.VCenter != Endpoint)
                throw new SafeError("This template references another vCenter. Select its original endpoint and try again.");
            template.Profile.Validate(await Service.Discover(template.Profile.Placement));
            Edit();
            cilium = template.CiliumVersion ?? "";
            (talos, kubernetes, labels) = (template.TalosVersion, template.KubernetesVersion, template.Labels ?? "");
            profile = vip = gateway = f5 = folderName = "";
            name = $"talos-{Guid.NewGuid():N}"[..12];
            busy = null;
            await ApplyDefaults(template.Profile);
            if (error == null) templateMessage = "Configuration copied. Select a new VIP and review placement.";
        }
        catch (Exception ex)
        {
            error = ex is SafeError ? ex.Message : "Template unavailable. Check the file size, format and vCenter inventory.";
        }
        finally { busy = null; }
    }

    private static string Unique(Resource[] options) => options.Length == 1 ? options[0].Id : "";

    private Task ChangeDc(string value)
    {
        dc = value;
        compute = pool = store = network = folder = "";
        return Refresh();
    }

    private Task ChangeCompute(string value)
    {
        compute = value;
        pool = store = network = folder = "";
        return Refresh();
    }

    private async Task Refresh()
    {
        if (busy is not null) return;
        busy = "Reading inventory…";
        inventory = null;
        var before = Selection;
        profileMessage = error = null;
        string Resolve(string id, Resource[] options)
        {
            if (options.Any(r => r.Id == id)) return id;
            if (id != "") error = "A selected inventory ID disappeared. Review all refreshed placement choices before proceeding.";
            return Unique(options);
        }
        try
        {
            profiles = await Service.ListProfiles();
            if (ActiveProfile == null) profile = "";
            var resources = await Service.Discover(new());
            dc = Resolve(before.Datacenter, resources.Datacenters);
            if (dc != "")
            {
                resources = await Service.Discover(new(dc));
                compute = Resolve(before.Compute, resources.Computes);
                if (compute != "")
                {
                    resources = await Service.Discover(new(dc, compute));
                    pool = Resolve(before.Pool, resources.Pools);
                    store = Resolve(before.Datastore, resources.Datastores);
                    network = Resolve(before.Network, resources.Networks);
                    folder = Resolve(before.Folder, resources.Folders);
                }
            }
            else compute = "";
            if (compute == "") pool = store = network = folder = "";
            inventory = resources;
        }
        catch (Exception ex)
        {
            inventory = null;
            error = ex is SafeError ? ex.Message : "Could not read inventory. Check vCenter settings and refresh.";
        }
        finally { busy = null; }
    }

    private void Edit() => (review, error, acceptOccupied, acceptPool, acceptOverrides, acceptCilium) = (null, null, false, false, false, false);

    private async Task Submit()
    {
        if (busy is not null || !Resolved) return;
        error = null;
        try
        {
            if (review is null)
            {
                busy = "Checking deployment…";
                var plan = new Plan(name.Trim(), vip.Trim(), new(dc, compute, pool, store, network, folder),
                    cpCpu, cpRam, workerCpu, workerRam, disk,
                    new(ClusterFolderName), Profile: ActiveProfile?.Name,
                    NewPool: string.IsNullOrWhiteSpace(childPool) ? null : new(childPool.Trim(), pool));
                review = await Service.Preflight(plan with
                {
                    ControlCount = controlCount,
                    WorkerCount = workerCount,
                    ScheduleControls = schedule,
                    SeparateControls = separate && controlCount > 1,
                    Groups = groups.Count == 0 ? null : groups.Select(g => g.ToGroup()).ToArray(),
                    TalosVersion = talos,
                    KubernetesVersion = kubernetes,
                    CiliumVersion = cilium == "" ? null : cilium,
                    Labels = string.IsNullOrWhiteSpace(labels) ? null : labels.Trim(),
                    GatewayVip = gateway == "" ? null : gateway,
                    F5Vip = f5 == "" ? null : f5
                });
            }
            else
            {
                busy = "Queuing…";
                int id = await Service.Deploy(review, acceptOccupied, acceptPool, acceptOverrides, acceptCilium);
                await OnDeployed.InvokeAsync(id);
            }
        }
        catch (Exception ex)
        {
            error = ex is SafeError ? ex.Message : "Could not confirm the request. Check the deployment list before retrying.";
        }
        finally { busy = null; }
    }
}
