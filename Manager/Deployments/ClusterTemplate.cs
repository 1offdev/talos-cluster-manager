using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.RepresentationModel;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Manager;

internal static class LimitedYaml
{
    // Reject object tags, aliases and excessive nesting before constructing a tree.
    internal static YamlStream Load(string yaml)
    {
        if (yaml.Length > 1024 * 1024) throw new InvalidDataException();
        var parser = new Parser(new StringReader(yaml));
        int depth = 0, count = 0;
        while (parser.MoveNext())
        {
            var item = parser.Current!;
            depth += item.NestingIncrease;
            if (depth > 40 || ++count > 50000 || item is AnchorAlias ||
                item is NodeEvent node && (!node.Anchor.IsEmpty || !node.Tag.IsEmpty))
                throw new InvalidDataException();
        }
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        return stream;
    }
}

// Positive list only. Never serialize the deployment record as a template.
internal record ClusterTemplate(string ApiVersion, string TalosVersion, string KubernetesVersion,
    EnvironmentProfile Profile, string? Labels = null, string? VCenter = null, string? CiliumVersion = null)
{
    const string Schema = "talos-manager/v1";
    public static ClusterTemplate From(Plan p) => new(Schema, p.TalosVersion, p.KubernetesVersion,
        new("Template", p.Placement with { Pool = p.NewPool?.Parent ?? p.Placement.Pool },
            p.ControlCpu, p.ControlRam, p.WorkerCpu, p.WorkerRam, p.Disk,
            new(p.ControlCount, p.WorkerCount, p.ScheduleControls, p.SeparateControls, p.Groups ?? [])), p.Labels, p.VCenter, p.CiliumVersion);

    public string Export() => new SerializerBuilder().WithNamingConvention(CamelCaseNamingConvention.Instance)
        .ConfigureDefaultValuesHandling(DefaultValuesHandling.OmitNull).Build().Serialize(this);

    public static ClusterTemplate Parse(string yaml)
    {
        try
        {
            if (yaml.Length > 32768) throw new InvalidDataException();
            var root = LimitedYaml.Load(yaml).Documents.Single().RootNode;
            var template = ConvertNode(root).Deserialize<ClusterTemplate>(new JsonSerializerOptions
            {
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
                NumberHandling = JsonNumberHandling.AllowReadingFromString,
                RespectNullableAnnotations = true,
                RespectRequiredConstructorParameters = true,
                UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
            })!;
            if (template.ApiVersion != Schema || template.Profile.Layout is null) throw new InvalidDataException();
            Release.Validate(new("", "", template.Profile.Placement, Labels: template.Labels,
                TalosVersion: template.TalosVersion, KubernetesVersion: template.KubernetesVersion, CiliumVersion: template.CiliumVersion));
            return template;
        }
        catch (Exception ex) when (ex is not SafeError)
        {
            throw new SafeError("Invalid template. Start with an exported talos-manager/v1 YAML file. Use one document without tags, anchors or extra fields.");
        }
    }

    static JsonNode ConvertNode(YamlNode node, string? name = null)
    {
        if (node is YamlMappingNode map)
        {
            var obj = new JsonObject();
            foreach (var pair in map.Children)
            {
                var key = ((YamlScalarNode)pair.Key).Value!;
                obj.Add(key, ConvertNode(pair.Value, key));
            }
            return obj;
        }
        if (node is YamlSequenceNode seq) return new JsonArray(seq.Children.Select(x => ConvertNode(x)).ToArray());
        var value = ((YamlScalarNode)node).Value ?? throw new InvalidDataException();
        if (name is "schedule" or "separate" or "separateHosts") return JsonValue.Create(bool.Parse(value));
        return JsonValue.Create(value);
    }
}
