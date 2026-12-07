using System.Text;
using System.Text.RegularExpressions;
using CosmicChimps.Aspire.Hosting.Caravana.Models;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace CosmicChimps.Aspire.Hosting.Caravana;

/// <summary>What the owner said about one service (resolved: no parameters left).</summary>
internal sealed record CaravanaServiceSettings
{
    internal List<(string Host, int? Port)> Domains { get; } = [];

    internal bool HasHealth { get; set; }
    internal string? HealthPath { get; set; }
    internal int? HealthPort { get; set; }

    internal CaravanaBackupEngine? BackupEngine { get; set; }
    internal string? BackupSchedule { get; set; }
    internal int? BackupKeep { get; set; }
    internal string? RestoreFrom { get; set; }
    internal string? RestoreSchedule { get; set; }

    internal List<OverlayIdentity> Identities { get; } = [];

    internal int? ReservedMB { get; set; }
    internal int? MaxMB { get; set; }

    internal bool Exclude { get; set; }

    /// <summary>Send nothing for this resource's app when it exists (<c>AppPerResource</c> only).</summary>
    internal bool SkipRedeploy { get; set; }
}

/// <summary>
/// A parameter whose value Caravana reads from a secret provider. <see cref="Sentinel"/> is what Aspire wrote
/// wherever the parameter is used; the transformer replaces it by a reference.
/// </summary>
internal sealed record ProviderSecret(string ParameterName, string Provider, string Path, string Sentinel)
{
    internal SecretReference Reference => new(Provider, Path);
}

internal sealed record TransformInput(
    string ComposeYaml,
    IReadOnlyDictionary<string, string> EnvValues,
    IReadOnlyDictionary<string, string> SecretValues,
    bool DeployDashboard,
    IReadOnlyDictionary<string, CaravanaServiceSettings> Services,
    IReadOnlyList<ProviderSecret>? ProviderSecrets = null,
    // True with Layout = AppPerResource: no "still refers to the excluded service" warning, see Transform.
    bool AppPerResource = false
);

internal sealed record TransformResult(
    string? Compose,
    IReadOnlyDictionary<string, ComposeOverlay> Services,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings
)
{
    internal bool Success => Errors.Count == 0;
}

/// <summary>
/// Turns Aspire's generated Compose file into what Caravana's <c>deployCompose</c> takes: the file
/// with every variable resolved, and the overlay. Pure: no I/O, no environment, no logging.
/// </summary>
/// <remarks>
/// Steps: (1) substitute every <c>${VAR}</c> (a variable without a value is an error naming it);
/// (2) drop the dashboard unless asked for and every excluded resource, with their
/// <c>depends_on</c> entries; (3) rename volumes to stable, valid names; (4) move every
/// environment entry that holds a secret's value to the overlay's secrets; (5) memory goes into the
/// file; domains, health and backup into the overlay.
/// </remarks>
internal static partial class CaravanaComposeTransformer
{
    // ${VAR}, ${VAR:-default}, ${VAR-default}; "$$" is Compose's escape for a literal "$".
    [GeneratedRegex(@"\$\$|\$\{(?<name>[A-Za-z_][A-Za-z0-9_]*)(?:(?<op>:?-)(?<default>[^}]*))?\}")]
    private static partial Regex VariablePattern();

    // The AppHost prefix Aspire puts before a volume's own name: "<apphost>-<10 hex>-<name>".
    [GeneratedRegex(@"^.*?-[0-9a-f]{10}-(?<name>.+)$")]
    private static partial Regex VolumePrefixPattern();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex SecretNamePattern();

    [GeneratedRegex(@"[^a-z0-9_-]")]
    private static partial Regex InvalidVolumeChars();

    // Secrets shorter than this only match an environment value that is exactly the secret.
    private const int MinSubstringSecretLength = 4;

    internal static TransformResult Transform(TransformInput input)
    {
        var errors = new List<string>();
        var warnings = new List<string>();

        YamlStream stream;
        try
        {
            stream = new YamlStream();
            stream.Load(new StringReader(input.ComposeYaml));
        }
        catch (YamlException ex)
        {
            return Failed($"The Compose file is not valid YAML: {ex.Message}");
        }

        if (stream.Documents.Count != 1 || stream.Documents[0].RootNode is not YamlMappingNode root)
            return Failed("The Compose file must be one YAML document that is a mapping.");
        if (Get(root, "services") is not YamlMappingNode services)
            return Failed("The Compose file has no 'services'.");

        // 1. Variables.
        // A provider secret's variable is always its sentinel: whatever else says the parameter has a value
        // (a stale .env, a typed secret of the same name) is never read, so it can't reach the request.
        var providers = input.ProviderSecrets ?? [];
        var providerKeys = providers.Select(p => CaravanaDeployer.EnvName(p.ParameterName)).ToHashSet(StringComparer.Ordinal);

        var variables = new Dictionary<string, string>(input.EnvValues, StringComparer.Ordinal);
        foreach (var (key, value) in input.SecretValues)
        {
            if (!string.IsNullOrEmpty(value) && !providerKeys.Contains(key))
                variables[key] = value;
        }
        foreach (var provider in providers)
            variables[CaravanaDeployer.EnvName(provider.ParameterName)] = provider.Sentinel;
        var missing = new SortedSet<string>(StringComparer.Ordinal);
        Substitute(root, variables, missing);
        foreach (var name in missing)
            errors.Add(
                $"The Compose file refers to ${{{name}}}, which has no value: it is not in the .env file "
                    + "Aspire wrote (is the parameter set?)."
            );

        // 2. Drop the dashboard and the excluded resources.
        var dropped = new HashSet<string>(StringComparer.Ordinal);
        var excludedByOwner = new List<string>();
        string? dashboardName = null;
        foreach (var (key, node) in services.Children.Select(kv => (Name: Name(kv.Key), kv.Value)))
        {
            if (IsDashboard(node))
            {
                dashboardName = key;
                if (!input.DeployDashboard)
                    dropped.Add(key);
            }
            if (input.Services.TryGetValue(key, out var s) && s.Exclude)
            {
                dropped.Add(key);
                excludedByOwner.Add(key);
            }
        }

        foreach (var (name, settings) in input.Services)
        {
            if (Get(services, name) is null)
            {
                if (settings.Exclude)
                    warnings.Add($"WithCaravanaExclude on '{name}': the Compose file has no such service.");
                else if (!dropped.Contains(name))
                    errors.Add(
                        $"A Caravana setting names resource '{name}', but the Compose file has no service of that name."
                    );
            }
        }

        foreach (var name in dropped)
            services.Children.Remove(new YamlScalarNode(name));

        foreach (var node in services.Children.Values.OfType<YamlMappingNode>())
        {
            DropDependsOn(node, dropped);
            if (dashboardName is not null && dropped.Contains(dashboardName))
                DropEnvironmentReferences(node, dashboardName);
        }
        // With one app per resource an excluded resource is a separate app that may well exist, and the
        // deploy flow checks that: a reference to it in another service's settings is expected there.
        foreach (var excluded in input.AppPerResource ? [] : excludedByOwner)
        {
            foreach (var (svcName, node) in services.Children.Select(kv => (Name(kv.Key), kv.Value)))
            {
                if (node is YamlMappingNode svc && EnvironmentReferences(svc, excluded) is { } variable)
                    warnings.Add(
                        $"Service '{svcName}' still refers to the excluded service '{excluded}' in {variable}."
                    );
            }
        }

        DropUnusedVolumes(root, services);

        // 3. Volumes: stable, valid names.
        RenameVolumes(root, services);

        // 4. Secrets: move every environment entry that holds a secret's value to the overlay.
        var secretValues = input
            .SecretValues.Where(kv => !string.IsNullOrEmpty(kv.Value) && !providerKeys.Contains(kv.Key))
            .ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
        var overlay = new Dictionary<string, ComposeOverlay>(StringComparer.Ordinal);
        var movedSecrets = new Dictionary<string, List<OverlaySecret>>(StringComparer.Ordinal);

        foreach (var (svcName, node) in services.Children.Select(kv => (Name(kv.Key), kv.Value)))
        {
            if (node is not YamlMappingNode svc)
                continue;
            var moved = MoveSecrets(svcName, svc, secretValues, providers, errors);
            if (moved.Count > 0)
                movedSecrets[svcName] = moved;
        }

        // A provider secret's stand-in anywhere else (a command, a label, a key) would be sent as it is.
        foreach (var provider in providers)
        {
            var where = FindScalar(root, "", provider.Sentinel);
            if (where is not null)
                errors.Add(
                    $"Provider secret parameter '{provider.ParameterName}' appears in {where}. Caravana reads a secret from "
                        + "a provider into an environment variable, so it can only be an environment variable's value, "
                        + "whole or inside a longer value: not part of a command, label or other field."
                );
        }

        // A secret in a command, a label or any other field would be sent in the clear.
        foreach (var (secretKey, secretValue) in secretValues)
        {
            if (secretValue.Length < MinSubstringSecretLength)
                continue;
            var where = FindScalar(root, "", secretValue);
            if (where is not null)
                errors.Add(
                    $"The value of secret parameter '{secretKey}' appears in {where}. Caravana keeps secrets as "
                        + "environment variables, so a secret can't be part of a command, label or other field."
                );
        }

        // 5. Memory into the file; domains, health and backup into the overlay.
        foreach (var (svcName, node) in services.Children.Select(kv => (Name(kv.Key), kv.Value)))
        {
            if (node is not YamlMappingNode svc)
                continue;
            input.Services.TryGetValue(svcName, out var settings);

            if (settings?.ReservedMB is { } reserved)
            {
                Set(svc, "mem_reservation", Quoted($"{reserved}m"));
                if (settings.MaxMB is { } max)
                    Set(svc, "mem_limit", Quoted($"{max}m"));
            }

            var ports = ContainerPorts(svc);
            var entry = BuildOverlay(
                settings,
                ports,
                movedSecrets.GetValueOrDefault(svcName)
            );
            if (!entry.IsEmpty)
                overlay[svcName] = entry;
        }

        if (errors.Count > 0)
            return new TransformResult(null, overlay, errors, warnings);

        // The last line of defence: no stand-in value may be in what is sent, whatever the steps above did.
        var serialized = Serialize(stream);
        if (providers.Count > 0)
        {
            var overlayJson = System.Text.Json.JsonSerializer.Serialize(overlay, CaravanaJson.Options);
            foreach (var provider in providers)
            {
                if (serialized.Contains(provider.Sentinel, StringComparison.Ordinal))
                    errors.Add($"Provider secret parameter '{provider.ParameterName}' is still in the Compose file after the transform. Nothing was sent.");
                if (overlayJson.Contains(provider.Sentinel, StringComparison.Ordinal))
                    errors.Add($"Provider secret parameter '{provider.ParameterName}' is still in the overlay after the transform. Nothing was sent.");
            }
            if (errors.Count > 0)
                return new TransformResult(null, overlay, errors, warnings);
        }

        return new TransformResult(serialized, overlay, errors, warnings);

        TransformResult Failed(string error) =>
            new(null, new Dictionary<string, ComposeOverlay>(), [error], warnings);
    }

    // ── 1. Variables ─────────────────────────────────────────────────────────

    private static void Substitute(YamlNode node, Dictionary<string, string> variables, SortedSet<string> missing)
    {
        switch (node)
        {
            case YamlScalarNode scalar when scalar.Value is { } text && text.Contains('$'):
                scalar.Value = VariablePattern()
                    .Replace(
                        text,
                        m =>
                        {
                            if (!m.Groups["name"].Success)
                                return m.Value; // "$$" stays: Caravana reads it as a literal "$".
                            var name = m.Groups["name"].Value;
                            var op = m.Groups["op"].Value;
                            var hasValue = variables.TryGetValue(name, out var value);
                            if (op.Length == 0)
                            {
                                // ${VAR}: a variable with no value, or an empty one, is an error.
                                if (hasValue && value!.Length > 0)
                                    return Escape(value);
                                missing.Add(name);
                                return m.Value;
                            }

                            // ${VAR:-default} uses the default when unset or empty; ${VAR-default} when unset.
                            var useValue = op == ":-" ? !string.IsNullOrEmpty(value) : hasValue;
                            return useValue ? Escape(value!) : m.Groups["default"].Value;
                        }
                    );
                break;
            case YamlMappingNode mapping:
                // Only values: changing a key in place would corrupt the mapping, and Aspire writes
                // no variables in keys.
                foreach (var value in mapping.Children.Values)
                    Substitute(value, variables, missing);
                break;
            case YamlSequenceNode sequence:
                foreach (var child in sequence.Children)
                    Substitute(child, variables, missing);
                break;
        }
    }

    // Caravana reads the file as Compose does, so a dollar sign that came from a value (not from the
    // file) must be written doubled or it would be read as the start of a variable.
    private static string Escape(string value) => value.Replace("$", "$$", StringComparison.Ordinal);

    private static string Unescape(string text) => text.Replace("$$", "$", StringComparison.Ordinal);

    // ── 2. Dropping services ─────────────────────────────────────────────────

    private static bool IsDashboard(YamlNode service) =>
        service is YamlMappingNode m
        && Get(m, "image") is YamlScalarNode { Value: { } image }
        && IsDashboardImage(image);

    // Aspire 13 published mcr.microsoft.com/dotnet/(nightly/)aspire-dashboard; Aspire 17 publishes
    // mcr.microsoft.com/aspire/(nightly/)dashboard. Match either, on the repository alone: the tag or
    // digest is stripped first, so a mirrored copy and a pinned digest still count.
    internal static bool IsDashboardImage(string image)
    {
        if (image.Contains("aspire-dashboard", StringComparison.OrdinalIgnoreCase))
            return true;

        var repository = image.Split('@')[0];
        var lastSlash = repository.LastIndexOf('/');
        var colon = repository.LastIndexOf(':');
        if (colon > lastSlash)
            repository = repository[..colon];
        return AspireDashboardRepository().IsMatch(repository);
    }

    [GeneratedRegex(@"(^|/)aspire/(nightly/)?dashboard$", RegexOptions.IgnoreCase)]
    private static partial Regex AspireDashboardRepository();

    private static void DropDependsOn(YamlMappingNode service, HashSet<string> dropped)
    {
        switch (Get(service, "depends_on"))
        {
            case YamlMappingNode map:
                foreach (var key in map.Children.Keys.Where(k => dropped.Contains(Name(k))).ToList())
                    map.Children.Remove(key);
                if (map.Children.Count == 0)
                    service.Children.Remove(new YamlScalarNode("depends_on"));
                break;
            case YamlSequenceNode seq:
                foreach (var child in seq.Children.Where(c => dropped.Contains(Name(c))).ToList())
                    seq.Children.Remove(child);
                if (seq.Children.Count == 0)
                    service.Children.Remove(new YamlScalarNode("depends_on"));
                break;
        }
    }

    // The dashboard is a telemetry sink; without it, the OTEL endpoint that points at it has nowhere to go.
    private static void DropEnvironmentReferences(YamlMappingNode service, string dashboardName)
    {
        if (Get(service, "environment") is YamlMappingNode env)
        {
            foreach (var (key, value) in env.Children.ToList())
            {
                if (value is YamlScalarNode { Value: { } text } && RefersTo(text, dashboardName))
                    env.Children.Remove(key);
            }
            if (env.Children.Count == 0)
                service.Children.Remove(new YamlScalarNode("environment"));
        }
    }

    private static string? EnvironmentReferences(YamlMappingNode service, string serviceName)
    {
        if (Get(service, "environment") is not YamlMappingNode env)
            return null;
        foreach (var (key, value) in env.Children)
        {
            if (value is YamlScalarNode { Value: { } text } && RefersTo(text, serviceName))
                return $"environment variable '{Name(key)}'";
        }
        return null;
    }

    private static bool RefersTo(string text, string serviceName) =>
        Regex.IsMatch(text, $"(?<![A-Za-z0-9_-]){Regex.Escape(serviceName)}(?![A-Za-z0-9_-])");

    private static void DropUnusedVolumes(YamlMappingNode root, YamlMappingNode services)
    {
        if (Get(root, "volumes") is not YamlMappingNode volumes)
            return;

        var used = new HashSet<string>(StringComparer.Ordinal);
        foreach (var svc in services.Children.Values.OfType<YamlMappingNode>())
        {
            foreach (var reference in VolumeReferences(svc))
                used.Add(reference.Source);
        }

        foreach (var key in volumes.Children.Keys.Where(k => !used.Contains(Name(k))).ToList())
            volumes.Children.Remove(key);
        if (volumes.Children.Count == 0)
            root.Children.Remove(new YamlScalarNode("volumes"));
    }

    // ── 3. Volumes ───────────────────────────────────────────────────────────

    private static void RenameVolumes(YamlMappingNode root, YamlMappingNode services)
    {
        if (Get(root, "volumes") is not YamlMappingNode volumes)
            return;

        var renames = new Dictionary<string, string>(StringComparer.Ordinal);
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var original in volumes.Children.Keys.Select(Name))
        {
            var stable = StableVolumeName(original);
            var name = stable;
            for (var n = 2; !taken.Add(name); n++)
            {
                var suffix = $"-{n}";
                name = stable[..Math.Min(stable.Length, 63 - suffix.Length)] + suffix;
            }
            renames[original] = name;
        }

        // Rebuild the top-level mapping in order, with the new keys.
        // The new definitions are empty: Aspire writes only `driver: local`, which is Caravana's
        // default, and a carried-over `name:` would defeat the rename.
        foreach (var key in volumes.Children.Keys.ToList())
            volumes.Children.Remove(key);
        foreach (var (_, renamed) in renames)
            volumes.Children.Add(new YamlScalarNode(renamed), new YamlMappingNode());

        foreach (var svc in services.Children.Values.OfType<YamlMappingNode>())
        {
            foreach (var reference in VolumeReferences(svc))
            {
                if (renames.TryGetValue(reference.Source, out var renamed))
                    reference.Rename(renamed);
            }
        }
    }

    /// <summary>The stable, valid name for an Aspire volume: <c>apphost-hash-seq-data</c> becomes <c>seq-data</c>.</summary>
    internal static string StableVolumeName(string original)
    {
        var name = original;
        var m = VolumePrefixPattern().Match(name);
        if (m.Success)
            name = m.Groups["name"].Value;

        name = InvalidVolumeChars().Replace(name.ToLowerInvariant(), "-").TrimStart('-', '_');
        if (name.Length > 63)
            name = name[..63];
        return name.Length == 0 ? "volume" : name;
    }

    internal sealed record VolumeReference(string Source, Action<string> Rename);

    internal static IEnumerable<VolumeReference> VolumeReferences(YamlMappingNode service)
    {
        if (Get(service, "volumes") is not YamlSequenceNode list)
            yield break;

        for (var i = 0; i < list.Children.Count; i++)
        {
            switch (list.Children[i])
            {
                case YamlMappingNode map
                    when (Get(map, "type") as YamlScalarNode)?.Value is null or "volume"
                        && Get(map, "source") is YamlScalarNode { Value: { } source } sourceNode:
                    yield return new VolumeReference(source, newName => sourceNode.Value = newName);
                    break;
                case YamlScalarNode { Value: { } text } scalar:
                    var colon = text.IndexOf(':');
                    if (colon <= 0)
                        break; // an anonymous volume
                    var src = text[..colon];
                    if (src.StartsWith('/') || src.StartsWith('.') || src.StartsWith('~'))
                        break; // a bind mount
                    var rest = text[colon..];
                    yield return new VolumeReference(src, newName => scalar.Value = newName + rest);
                    break;
            }
        }
    }

    // ── 4. Secrets ───────────────────────────────────────────────────────────

    private static bool HoldsSecretValue(string value, IReadOnlyDictionary<string, string> secrets) =>
        secrets.Values.Any(s => value == s || (s.Length >= MinSubstringSecretLength && value.Contains(s, StringComparison.Ordinal)));

    // Caravana's limits on one secret's template (research of Caravana feature 053).
    private const int MaxTemplateRefs = 16;
    private const int MaxTemplateBytes = 4096;
    private const int MaxRefNameLength = 64;

    [GeneratedRegex(@"[^A-Za-z0-9_]")]
    private static partial Regex InvalidRefNameChars();

    /// <summary>
    /// <c>Host=db;Password=SENTINEL</c> becomes <c>Host=db;Password=${db_password}</c> with a ref for each parameter.
    /// The text around the stand-ins is literal, so each of its dollar signs is written <c>$$</c>.
    /// </summary>
    private static OverlaySecret? BuildTemplate(
        string serviceName,
        string key,
        string value,
        IReadOnlyList<ProviderSecret> found,
        List<string> errors
    )
    {
        var refNames = new Dictionary<string, string>(StringComparer.Ordinal); // parameter name -> ref name
        var refs = new Dictionary<string, SecretReference>(StringComparer.Ordinal);
        var template = new StringBuilder();

        var pattern = new Regex(
            string.Join("|", found.OrderByDescending(p => p.Sentinel.Length).Select(p => Regex.Escape(p.Sentinel))),
            RegexOptions.CultureInvariant
        );
        var position = 0;
        foreach (var match in pattern.Matches(value).Cast<Match>())
        {
            template.Append(value[position..match.Index].Replace("$", "$$", StringComparison.Ordinal));
            var provider = found.First(p => p.Sentinel == match.Value);
            if (!refNames.TryGetValue(provider.ParameterName, out var refName))
            {
                refName = RefName(provider.ParameterName, refs.Keys);
                refNames[provider.ParameterName] = refName;
                refs[refName] = provider.Reference;
            }
            template.Append("${").Append(refName).Append('}');
            position = match.Index + match.Length;
        }
        template.Append(value[position..].Replace("$", "$$", StringComparison.Ordinal));

        var where = $"Environment variable '{key}' of service '{serviceName}'";
        if (refs.Count > MaxTemplateRefs)
        {
            errors.Add($"{where} uses {refs.Count} provider secrets: Caravana allows {MaxTemplateRefs} in one value.");
            return null;
        }
        if (Encoding.UTF8.GetByteCount(template.ToString()) > MaxTemplateBytes)
        {
            errors.Add($"{where} is longer than the {MaxTemplateBytes} bytes Caravana allows for a value that holds provider secrets.");
            return null;
        }
        return OverlaySecret.FromTemplate(key, template.ToString(), refs);
    }

    /// <summary>
    /// A ref name for a parameter: its name with every character that isn't a letter, digit or '_' made '_', not
    /// starting with a digit, at most 64 characters, and not already taken in this secret.
    /// </summary>
    internal static string RefName(string parameterName, IEnumerable<string> taken)
    {
        var name = InvalidRefNameChars().Replace(parameterName, "_");
        if (name.Length == 0 || char.IsAsciiDigit(name[0]))
            name = "_" + name;
        if (name.Length > MaxRefNameLength)
            name = name[..MaxRefNameLength];

        var used = taken.ToHashSet(StringComparer.Ordinal);
        var candidate = name;
        for (var n = 2; used.Contains(candidate); n++)
        {
            var suffix = $"_{n}";
            candidate = name[..Math.Min(name.Length, MaxRefNameLength - suffix.Length)] + suffix;
        }
        return candidate;
    }

    private static List<OverlaySecret> MoveSecrets(
        string serviceName,
        YamlMappingNode service,
        IReadOnlyDictionary<string, string> secrets,
        IReadOnlyList<ProviderSecret> providers,
        List<string> errors
    )
    {
        var moved = new List<OverlaySecret>();
        if (secrets.Count == 0 && providers.Count == 0)
            return moved;

        bool ValidName(string key)
        {
            if (SecretNamePattern().IsMatch(key))
                return true;
            errors.Add(
                $"Environment variable '{key}' of service '{serviceName}' holds a secret, but its name is not a "
                    + "valid Caravana secret name (letters, digits and '_', not starting with a digit)."
            );
            return false;
        }

        // True when the entry holds a secret (and so leaves the file, even when it can't be sent).
        bool Move(string key, string escaped)
        {
            var value = Unescape(escaped);
            var found = providers.Where(p => value.Contains(p.Sentinel, StringComparison.Ordinal)).ToList();
            if (found.Count > 0)
            {
                // The stand-ins are cut out first, so what is left is only the text around them.
                var rest = value;
                foreach (var provider in found)
                    rest = rest.Replace(provider.Sentinel, "\0", StringComparison.Ordinal);
                if (HoldsSecretValue(rest, secrets))
                {
                    errors.Add(
                        $"Environment variable '{key}' of service '{serviceName}' mixes a provider secret ("
                            + string.Join(", ", found.Select(p => $"'{p.ParameterName}'"))
                            + ") with a typed secret in one value: Caravana can't make one secret from both. "
                            + "Make every secret in it a provider secret, or give the typed one its own environment variable."
                    );
                    return true;
                }

                if (!ValidName(key))
                    return true;

                if (found.Count == 1 && value == found[0].Sentinel)
                {
                    moved.Add(OverlaySecret.FromProvider(key, found[0].Reference));
                    return true;
                }

                if (BuildTemplate(serviceName, key, value, found, errors) is { } template)
                    moved.Add(template);
                return true;
            }

            if (!HoldsSecretValue(value, secrets))
                return false;
            if (ValidName(key))
                moved.Add(new OverlaySecret(key, value));
            return true;
        }

        switch (Get(service, "environment"))
        {
            case YamlMappingNode env:
                foreach (var (key, value) in env.Children.ToList())
                {
                    if (value is YamlScalarNode { Value: { } text } && Move(Name(key), text))
                        env.Children.Remove(key);
                }
                if (env.Children.Count == 0)
                    service.Children.Remove(new YamlScalarNode("environment"));
                break;

            case YamlSequenceNode list:
                foreach (var item in list.Children.ToList())
                {
                    if (item is not YamlScalarNode { Value: { } line })
                        continue;
                    var eq = line.IndexOf('=');
                    if (eq > 0 && Move(line[..eq], line[(eq + 1)..]))
                        list.Children.Remove(item);
                }
                if (list.Children.Count == 0)
                    service.Children.Remove(new YamlScalarNode("environment"));
                break;
        }

        return moved;
    }

    /// <summary>The path of the first scalar that contains <paramref name="needle"/>, or null.</summary>
    private static string? FindScalar(YamlNode node, string path, string needle)
    {
        switch (node)
        {
            case YamlScalarNode { Value: { } text } when Unescape(text).Contains(needle, StringComparison.Ordinal):
                return path.Length == 0 ? "the Compose file" : path;
            case YamlMappingNode mapping:
                foreach (var (key, value) in mapping.Children)
                {
                    var childPath = path.Length == 0 ? Name(key) : $"{path}.{Name(key)}";
                    if (FindScalar(key, childPath, needle) is not null)
                        return childPath + " (a key)";
                    if (FindScalar(value, childPath, needle) is { } found)
                        return found;
                }
                break;
            case YamlSequenceNode sequence:
                for (var i = 0; i < sequence.Children.Count; i++)
                {
                    if (FindScalar(sequence.Children[i], $"{path}[{i}]", needle) is { } found)
                        return found;
                }
                break;
        }
        return null;
    }

    // ── 5. Overlay ───────────────────────────────────────────────────────────

    private static ComposeOverlay BuildOverlay(
        CaravanaServiceSettings? settings,
        IReadOnlyList<int> ports,
        List<OverlaySecret>? secrets
    )
    {
        // With more than one port, Caravana can't guess which one the domain and the health check
        // mean. The first published port (else the first exposed one) is the service's front.
        int? front = ports.Count > 1 ? ports[0] : null;

        List<OverlayDomain>? domains = null;
        if (settings is { Domains.Count: > 0 })
            domains = settings.Domains.Select(d => new OverlayDomain(d.Host, d.Port ?? front)).ToList();

        OverlayHealth? health = null;
        if (settings is { HasHealth: true })
            health = new OverlayHealth(settings.HealthPath, settings.HealthPort ?? front);
        else if (front is not null)
            health = new OverlayHealth(null, front);

        OverlayBackup? backup = null;
        if (settings?.BackupEngine is { } engine)
            backup = new OverlayBackup(
                engine == CaravanaBackupEngine.Postgres ? "postgres" : "volume",
                settings.BackupSchedule,
                settings.BackupKeep,
                settings.RestoreFrom is { } from && settings.RestoreSchedule is { } schedule
                    ? new OverlayRestore(schedule, from)
                    : null
            );

        return new ComposeOverlay
        {
            Domains = domains,
            Health = health,
            Secrets = secrets is { Count: > 0 } ? secrets : null,
            Backup = backup,
            Identities = settings is { Identities.Count: > 0 } ? settings.Identities : null,
        };
    }

    /// <summary>The container ports a service lists: published ones first, then exposed ones; distinct.</summary>
    private static List<int> ContainerPorts(YamlMappingNode service)
    {
        var ports = new List<int>();
        foreach (var key in new[] { "ports", "expose" })
        {
            if (Get(service, key) is not YamlSequenceNode list)
                continue;
            foreach (var item in list.Children)
            {
                string? text = item switch
                {
                    YamlScalarNode s => s.Value,
                    YamlMappingNode m => (Get(m, "target") as YamlScalarNode)?.Value,
                    _ => null,
                };
                if (text is null)
                    continue;
                var slash = text.IndexOf('/');
                if (slash >= 0)
                    text = text[..slash];
                var colon = text.LastIndexOf(':');
                if (colon >= 0)
                    text = text[(colon + 1)..];
                if (int.TryParse(text, out var port) && !ports.Contains(port))
                    ports.Add(port);
            }
        }
        return ports;
    }

    // ── YAML helpers ─────────────────────────────────────────────────────────

    internal static string Name(YamlNode node) => (node as YamlScalarNode)?.Value ?? string.Empty;

    internal static YamlNode? Get(YamlMappingNode mapping, string key) =>
        mapping.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;

    private static void Set(YamlMappingNode mapping, string key, YamlNode value) =>
        mapping.Children[new YamlScalarNode(key)] = value;

    private static YamlScalarNode Quoted(string value) =>
        new(value) { Style = ScalarStyle.DoubleQuoted };

    internal static string Serialize(YamlStream stream)
    {
        var sb = new StringBuilder();
        using (var writer = new StringWriter(sb))
            stream.Save(writer, assignAnchors: false);

        // Save() writes the document markers; the file is a single document without them.
        var text = sb.ToString().Replace("\r\n", "\n");
        var lines = text.Split('\n').ToList();
        if (lines.Count > 0 && lines[0] == "---")
            lines.RemoveAt(0);
        var end = lines.FindLastIndex(l => l == "...");
        if (end >= 0)
            lines.RemoveAt(end);
        return string.Join('\n', lines).TrimEnd() + "\n";
    }
}
