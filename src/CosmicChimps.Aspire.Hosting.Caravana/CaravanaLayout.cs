namespace CosmicChimps.Aspire.Hosting.Caravana;

/// <summary>How the AppHost is laid out in Caravana.</summary>
public enum CaravanaLayout
{
    /// <summary>One Compose app: each resource is a service of it. The default.</summary>
    Compose,

    /// <summary>
    /// One Caravana app per Aspire resource, each with one service named after the resource, all in one
    /// project (by default named after the AppHost). Lets a deploy leave a resource alone
    /// (<c>WithCaravanaSkipRedeploy</c>) and gives each resource its own deployments and history. Needs
    /// Caravana 0.25.2 or later and an API token from a person with the <c>maintain</c> role on the project.
    /// </summary>
    AppPerResource,
}
