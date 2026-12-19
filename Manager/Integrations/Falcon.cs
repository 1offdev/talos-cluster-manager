namespace Manager;

internal static class Falcon
{
    internal const string Controller = "deployment/falcon-operator-controller-manager";
    internal static readonly string[] Resources = ["falconadmissions", "falconcontainers", "falcondeployments",
        "falconimageanalyzers", "falconnodesensors"];
    internal static readonly string[] Definitions = Resources
        .Select(resource => $"customresourcedefinition/{resource}.falcon.crowdstrike.com").ToArray();
}
