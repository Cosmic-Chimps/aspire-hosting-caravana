using System.Text.RegularExpressions;

namespace CosmicChimps.Aspire.Hosting.Caravana;

/// <summary>
/// Where an app lives in Caravana, and the app ID that place makes. Mirrors Caravana's own rule
/// (<c>internal/app/place.go</c>): the bare name in <c>default</c>/<c>production</c>, otherwise
/// <c>&lt;project&gt;--&lt;environment&gt;--&lt;name&gt;</c>.
/// </summary>
internal static partial class CaravanaPlace
{
    /// <summary>Caravana's limit: the app ID, a dash and the name of the app's service together.</summary>
    internal const int MaxAppAndServiceLength = 63;

    internal const string DefaultProject = "default";
    internal const string DefaultEnvironment = "production";
    private const string Separator = "--";

    /// <summary>A lowercase DNS label with single dashes, at most 63 characters (Caravana's <c>Name</c>).</summary>
    [GeneratedRegex("^[a-z0-9]+(-[a-z0-9]+)*$")]
    private static partial Regex NameRegex();

    internal static bool IsValidName(string name) =>
        name.Length is > 0 and <= 63 && NameRegex().IsMatch(name);

    /// <summary>The ID of the app in this place. Names must be valid (see <see cref="Validate"/>).</summary>
    internal static string AppId(string project, string environment, string name) =>
        project == DefaultProject && environment == DefaultEnvironment
            ? name
            : string.Join(Separator, project, environment, name);

    /// <summary>The problems with the three names, each naming the setting. Empty when all are fine.</summary>
    internal static IReadOnlyList<string> Validate(string project, string environment, string name) =>
        Problems([("Project", project), ("Environment", environment), ("AppName", name)]);

    /// <summary>As <see cref="Validate"/>, for the project and environment alone (each app has its resource's name).</summary>
    internal static IReadOnlyList<string> ValidatePlace(string project, string environment) =>
        Problems([("Project", project), ("Environment", environment)]);

    private static List<string> Problems(IEnumerable<(string Setting, string Value)> names)
    {
        var problems = new List<string>();
        foreach (var (setting, value) in names)
        {
            if (!IsValidName(value))
                problems.Add(
                    $"{setting} '{value}' is not a Caravana name: lowercase letters, numbers and single dashes, "
                        + "at most 63 characters."
                );
        }
        return problems;
    }
}
