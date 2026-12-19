using System.Text.Json;

namespace Manager;

internal sealed partial class IntegrationInstaller
{
    private async Task ConfigureService(Job job, IntegrationOptions options)
    {
        foreach (var prerequisite in app.Dependencies)
        {
            var controller = AddOn.Get(prerequisite);
            var sample = await IntegrationProbe.Read(tools, dir, job.Plan, controller, ct);
            if (sample.State != "Healthy") throw new SafeError($"Check {controller.Label} readiness before continuing.");
        }
        if (app.Id == "storage")
        {
            await Storage(job.Name, options.Scope);
            return;
        }
        await Listener(job.Plan, options);
    }

    private Task DryRun(object resource) => Run("kubectl", ["create", "--dry-run=server", "-f", "-"],
        "Admission check failed. Inspect existing objects, permissions and policy.", JsonSerializer.Serialize(resource));

    private async Task Storage(string cluster, string policy)
    {
        const string driver = "csi.vsphere.vmware.com";
        await Run("kubectl", ["get", "csidriver/" + driver, "-o", "name"], "Check the vSphere CSI driver registration.");
        var name = cluster + "-vsphere";
        var spec = StorageManifest(name, policy);
        await DryRun(spec);
        await Create(spec, "storage class");
        var output = await Run("kubectl", ["get", "storageclass/" + name, "-o", "json"], "Could not verify storage class.");
        using var resource = JsonDocument.Parse(output);
        if (!IntegrationProbe.ExpectedStorage(resource.RootElement, policy))
            throw new SafeError("Stored class differs from the requested policy. Inspect the class before use.");
    }

    private async Task Listener(Plan plan, IntegrationOptions reviewed)
    {
        var secret = reviewed.Scope;
        const string group = "gateway.networking.k8s.io";
        var ns = app.Namespace;
        var name = plan.Name + "-envoy";
        var cert = await Run("kubectl", ["get", "secret/" + secret, "-n", ns, "-o", "jsonpath={.type}"],
            "Check that the talos-ingress namespace and TLS Secret exist.");
        if (cert.Trim() != "kubernetes.io/tls") throw new SafeError("A Kubernetes TLS Secret is required.");
        var routes = await Run("kubectl", ["get", $"--raw=/apis/{group}/v1/namespaces/{ns}/httproutes?limit=1"],
            "Cannot verify route isolation.");
        using var routeList = JsonDocument.Parse(routes);
        if (routeList.RootElement.GetProperty("items").GetArrayLength() != 0)
            throw new SafeError("Use an empty talos-ingress route namespace. Review existing routes before exposing HTTPS.");
        var classes = await Run("kubectl", ["get", $"--raw=/apis/{group}/v1/gateways?limit=100"],
            "Cannot check for gateways already using the proposed class.");
        using var gateways = JsonDocument.Parse(classes);
        if (gateways.RootElement.GetProperty("metadata").TryGetProperty("continue", out var next) && !string.IsNullOrEmpty(next.GetString()))
            throw new SafeError("Gateway inventory exceeds the 100-object preflight limit. Configure the listener separately.");
        if (gateways.RootElement.GetProperty("items").EnumerateArray().Any(g => g.GetProperty("spec").GetProperty("gatewayClassName").GetString() == name))
            throw new SafeError("A gateway already references this class. Review existing traffic before installing.");
        var pool = await Run("kubectl", ["get", "ipaddresspools.metallb.io/talos-gateway", "-n", "metallb-system", "-o", "json"],
            "Cannot verify the MetalLB address pool.");
        using var document = JsonDocument.Parse(pool);
        var poolSpec = document.RootElement.GetProperty("spec");
        var addresses = poolSpec.GetProperty("addresses");
        if (addresses.GetArrayLength() != 1 || addresses[0].GetString() != plan.GatewayVip + "/32" ||
            !poolSpec.TryGetProperty("autoAssign", out var automatic) || automatic.ValueKind != JsonValueKind.False)
            throw new SafeError("MetalLB must reserve exactly the gateway address with automatic allocation disabled.");

        var (gatewayClass, gateway) = GatewayManifests(plan, reviewed);
        await DryRun(gatewayClass);
        await DryRun(gateway);
        await Create(gatewayClass, "gateway class");
        await Run("kubectl", ["wait", "--for=condition=Accepted", "gatewayclass." + group + "/" + name, "--timeout=90s"],
            "Envoy has not accepted the gateway class.", timeout: 100);
        await Create(gateway, "HTTPS gateway");
        await Run("kubectl", ["wait", "--for=condition=Programmed", "gateway." + group + "/" + name, "-n", ns, "--timeout=240s"],
            "Check gateway programming, MetalLB and certificate references.", timeout: 250);
        var sample = await IntegrationProbe.Read(tools, dir, plan, app, ct, reviewed);
        if (sample.State != "Healthy") throw new SafeError(sample.Detail);
    }

    internal static object StorageManifest(string name, string policy)
    {
        const string driver = "csi.vsphere.vmware.com";
        return new
        {
            apiVersion = "storage.k8s.io/v1",
            kind = "StorageClass",
            metadata = new { name },
            provisioner = driver,
            reclaimPolicy = "Retain",
            volumeBindingMode = "WaitForFirstConsumer",
            parameters = new { storagepolicyname = policy }
        };
    }

    internal static (object Class, object Listener) GatewayManifests(Plan plan, IntegrationOptions reviewed)
    {
        var hostname = reviewed.Target;
        var secret = reviewed.Scope;
        const string group = "gateway.networking.k8s.io";
        var ns = AddOn.Get("listener").Namespace;
        var name = plan.Name + "-envoy";
        var gatewayClass = new
        {
            apiVersion = group + "/v1",
            kind = "GatewayClass",
            metadata = new { name },
            spec = new { controllerName = "gateway.envoyproxy.io/gatewayclass-controller" }
        };
        var gateway = new
        {
            apiVersion = group + "/v1",
            kind = "Gateway",
            metadata = new { name, @namespace = ns },
            spec = new
            {
                gatewayClassName = name,
                infrastructure = new
                {
                    annotations = new Dictionary<string, string>
                    {
                        ["metallb.io/address-pool"] = "talos-gateway",
                        ["metallb.io/loadBalancerIPs"] = plan.GatewayVip!
                    }
                },
                listeners = new[]
                {
                    new
                    {
                        name = "https", protocol = "HTTPS", hostname, port = 443,
                        tls = new { mode = "Terminate", certificateRefs = new[] { new { group = "", kind = "Secret", name = secret } } },
                        allowedRoutes = new { namespaces = new { from = "Same" }, kinds = new[] { new { group, kind = "HTTPRoute" } } }
                    }
                }
            }
        };
        return (gatewayClass, gateway);
    }
}
