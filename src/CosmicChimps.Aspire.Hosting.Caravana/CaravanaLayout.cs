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
    /// Caravana 0.25.2 or later and a token that covers the whole project: a project deploy token (Caravana
    /// 0.27.0 or later).
    /// </summary>
    AppPerResource,
}
