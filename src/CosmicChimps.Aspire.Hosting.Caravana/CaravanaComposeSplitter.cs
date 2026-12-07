using CosmicChimps.Aspire.Hosting.Caravana.Models;
using YamlDotNet.RepresentationModel;
using static CosmicChimps.Aspire.Hosting.Caravana.CaravanaComposeTransformer;

namespace CosmicChimps.Aspire.Hosting.Caravana;

/// <summary>
/// One Aspire resource as its own Caravana app: a Compose file with that one service, its overlay, and the
/// services it waited for in the file it was cut from.
/// </summary>
/// <param name="Name">The service's name, which is also the app's name.</param>
/// <param name="ComposeYaml">A Compose file with only this service, its volumes and its networks.</param>
/// <param name="Overlay">The service's entry of the transform's overlay, or null when it has none.</param>
/// <param name="DependsOn">The names the service's <c>depends_on</c> held. The file has no <c>depends_on</c> left.</param>
internal sealed record ResourceApp(string Name, string ComposeYaml, ComposeOverlay? Overlay, IReadOnlyList<string> DependsOn);

/// <summary>
/// Cuts the transformed Compose file into one single-service file per service, and orders them for deploying.
/// Pure: no I/O, no logging.
/// </summary>
internal static class CaravanaComposeSplitter
{
    /// <summary>
    /// One <see cref="ResourceApp"/> per service of <paramref name="composeYaml"/>, in file order. Each file
    /// keeps what its service uses (its volumes, its networks) and every top-level key that isn't a collection
    /// of services, volumes or networks (<c>name:</c>, <c>x-*</c>), written the way the transform writes it.
    /// </summary>
    internal static IReadOnlyList<ResourceApp> Split(string composeYaml, IReadOnlyDictionary<string, ComposeOverlay> overlays)
    {
        var names = ServiceNames(composeYaml);
        var apps = new List<ResourceApp>(names.Count);
        foreach (var name in names)
        {
            // Each piece is cut from a fresh copy of the file, so no node is shared between two of them.
            var stream = Load(composeYaml);
            var root = (YamlMappingNode)stream.Documents[0].RootNode;
            var services = (YamlMappingNode)Get(root, "services")!;

            foreach (var other in services.Children.Keys.Where(k => Name(k) != name).ToList())
                services.Children.Remove(other);
            var service = (YamlMappingNode)services.Children.Values.Single();

            var dependsOn = TakeDependsOn(service);
            KeepOnly(root, "volumes", VolumeReferences(service).Select(v => v.Source));
            KeepOnly(root, "networks", NetworkNames(service));

            apps.Add(
                new ResourceApp(name, Serialize(stream), overlays.GetValueOrDefault(name), dependsOn)
            );
        }
        return apps;
    }

    /// <summary>
    /// The apps in layers: every app in a layer waits only for apps in earlier layers. An app that waits
    /// for nothing is in the first layer. Within a layer the apps keep their order. A dependency that is not
    /// among <paramref name="apps"/> is ignored (the transform already dropped the entries for the services it
    /// left out, and the flow leaves out the apps it won't send). A cycle throws, naming the services in it.
    /// </summary>
    internal static IReadOnlyList<IReadOnlyList<ResourceApp>> Waves(IReadOnlyList<ResourceApp> apps)
    {
        var present = apps.Select(a => a.Name).ToHashSet(StringComparer.Ordinal);
        var placed = new HashSet<string>(StringComparer.Ordinal);
        var remaining = apps.ToList();
        var waves = new List<IReadOnlyList<ResourceApp>>();

        while (remaining.Count > 0)
        {
            var wave = remaining
                .Where(a => a.DependsOn.All(d => !present.Contains(d) || placed.Contains(d)))
                .ToList();
            if (wave.Count == 0)
                throw new CaravanaDeployException(
                    "These resources wait for each other, so none of them can go first: "
                        + string.Join(", ", remaining.Select(a => $"'{a.Name}'"))
                        + ". Remove the cycle from the WaitFor calls."
                );

            waves.Add(wave);
            foreach (var app in wave)
            {
                placed.Add(app.Name);
                remaining.Remove(app);
            }
        }
        return waves;
    }

    private static YamlStream Load(string composeYaml)
    {
        try
        {
            var stream = new YamlStream();
            stream.Load(new StringReader(composeYaml));
            if (stream.Documents.Count == 1 && stream.Documents[0].RootNode is YamlMappingNode root && Get(root, "services") is YamlMappingNode)
                return stream;
        }
        catch (YamlDotNet.Core.YamlException)
        {
            // Said below, the same way as a file that parses but has no services.
        }
        throw new CaravanaDeployException("The Compose file to split is not a YAML mapping with 'services'.");
    }

    private static List<string> ServiceNames(string composeYaml)
    {
        var root = (YamlMappingNode)Load(composeYaml).Documents[0].RootNode;
        return ((YamlMappingNode)Get(root, "services")!).Children.Keys.Select(Name).ToList();
    }

    /// <summary>Removes the service's <c>depends_on</c> and returns the services it named, in order.</summary>
    private static List<string> TakeDependsOn(YamlMappingNode service)
    {
        var names = Get(service, "depends_on") switch
        {
            YamlMappingNode map => map.Children.Keys.Select(Name).ToList(),
            YamlSequenceNode seq => seq.Children.Select(Name).ToList(),
            _ => [],
        };
        service.Children.Remove(new YamlScalarNode("depends_on"));
        return names;
    }

    /// <summary>The networks a service names: a list of names, or a mapping keyed by them.</summary>
    private static IEnumerable<string> NetworkNames(YamlMappingNode service) =>
        Get(service, "networks") switch
        {
            YamlMappingNode map => map.Children.Keys.Select(Name),
            YamlSequenceNode seq => seq.Children.Select(Name),
            _ => [],
        };

    /// <summary>Keeps the entries of the top-level <paramref name="key"/> that are in <paramref name="used"/>, and drops the key when none is.</summary>
    private static void KeepOnly(YamlMappingNode root, string key, IEnumerable<string> used)
    {
        if (Get(root, key) is not YamlMappingNode definitions)
            return;

        var keep = used.ToHashSet(StringComparer.Ordinal);
        foreach (var definition in definitions.Children.Keys.Where(k => !keep.Contains(Name(k))).ToList())
            definitions.Children.Remove(definition);
        if (definitions.Children.Count == 0)
            root.Children.Remove(new YamlScalarNode(key));
    }
}
