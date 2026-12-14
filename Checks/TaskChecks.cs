using Manager;

static class TaskChecks
{
    public static async Task Run()
    {
        var connection = new Connection("https://test.invalid/", "test", "test");
        var placement = new Placement(Guid.Empty + "/Datacenter:1", "ClusterComputeResource:1",
            "ResourcePool:1", "Datastore:1", "Network:1", "Folder:1");
        var plan = new Plan("test", "192.0.2.99", placement);
        var node = new Node("cp1", true, "VirtualMachine:vm-1");
        var tools = new Migration();
        var vm = new Vmware(tools);
        if (await vm.Address(connection, plan, node, default) != "192.0.2.1" || tools.Polls != 0)
            throw new Exception("DHCP discovery required idle tasks");
        await vm.PowerOn(connection, plan, node, default);
        if (tools.Polls != 2) throw new Exception("Power reconciliation did not wait for migration");

        var busy = new Migration();
        try
        {
            await new Govc(busy, connection, default).WaitForIdle(node.Id!, node.Name, TimeSpan.FromMilliseconds(100));
            throw new Exception("Busy VM passed idle check");
        }
        catch (SafeError e) when (e.Message.Contains("Recent Tasks") && busy.Polls == 1) { }
        using var stop = new CancellationTokenSource();
        var pending = new Vmware(new Migration()).PowerOn(connection, plan, node, stop.Token);
        stop.Cancel();
        try { await pending; throw new Exception("Ignored cancellation"); }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        Console.WriteLine("PASS guest IP during migration, power reconciliation, task timeout and cancellation");
    }

    sealed class Migration : ITools
    {
        public int Polls;

        public Task<Result> Run(string tool, string[] args, CancellationToken ct, Dictionary<string, string>? env = null,
            string? cwd = null, int seconds = 120, string? input = null)
        {
            var output = args switch
            {
                ["about", "-json"] => """{"about":{"apiType":"VirtualCenter","instanceUuid":"00000000-0000-0000-0000-000000000000"}}""",
                ["tasks", "-json", "-b", "24h", "-s", "queued", "-s", "running", "VirtualMachine:vm-1"] =>
                    ++Polls == 1 ? """{"tasks":[{"name":"MigrateVM_Task","state":"running"}]}""" : "",
                ["collect", "-json", "VirtualMachine:vm-1", "guest.ipAddress", ..] =>
                    """[{"name":"runtime.powerState","val":"poweredOn"},{"name":"guest.ipAddress","val":"192.0.2.1"}]""",
                ["collect", "-json", "VirtualMachine:vm-1", "name", ..] when Polls != 1 => """
                    [
                      {"name":"name","val":"cp1"},
                      {"name":"config.annotation","val":"Talos Cluster Manager / cp1"},
                      {"name":"parent","val":{"type":"Folder","value":"1"}},
                      {"name":"resourcePool","val":{"type":"ResourcePool","value":"1"}},
                      {"name":"network","val":{"_value":[{"type":"Network","value":"1"}]}},
                      {"name":"datastore","val":{"_value":[{"type":"Datastore","value":"1"}]}},
                      {"name":"config.template","val":false},
                      {"name":"runtime.connectionState","val":"connected"},
                      {"name":"runtime.powerState","val":"poweredOn"}
                    ]
                    """,
                _ => throw new Exception("Unexpected or premature govc operation " + args[0])
            };
            return Task.FromResult(new Result(0, output, ""));
        }
    }
}
