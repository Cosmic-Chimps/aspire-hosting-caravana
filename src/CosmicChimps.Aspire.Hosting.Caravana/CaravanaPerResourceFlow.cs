using CosmicChimps.Aspire.Hosting.Caravana.Models;
using Microsoft.Extensions.Logging;

namespace CosmicChimps.Aspire.Hosting.Caravana;

/// <summary>What happened to one resource's app.</summary>
internal enum AppOutcomeKind
{
    /// <summary>A deployment was sent and is healthy (or was sent, with <c>WaitForDeployment</c> off).</summary>
    Deployed,

    /// <summary>A deployment was sent for an app that exists, and Caravana says it replaced no service.</summary>
    Unchanged,

    /// <summary>The app exists and <c>WithCaravanaSkipRedeploy</c> says to leave it: nothing was sent.</summary>
    Skipped,

    /// <summary><c>WithCaravanaExclude</c>: nothing was sent for it.</summary>
    Excluded,

    /// <summary>The deployment failed, or could not be sent.</summary>
    Failed,

    /// <summary>An earlier wave failed, so nothing was sent for it.</summary>
    NotReached,
}

internal sealed record AppOutcome(string Name, AppOutcomeKind Kind, DeploymentInfo? Deployment = null, string? Detail = null)
{
    /// <summary>One line: what happened, with the deployment and the services it replaced when known.</summary>
    internal string Describe() =>
        Kind switch
        {
            AppOutcomeKind.Deployed => "deployed" + DeploymentText(),
            AppOutcomeKind.Unchanged => "unchanged" + DeploymentText(),
            AppOutcomeKind.Skipped => "skipped: the app exists and is left as it is",
            AppOutcomeKind.Excluded => "excluded" + (Detail is null ? "" : $": {Detail}"),
            AppOutcomeKind.Failed => $"failed: {Detail}",
            _ => "not reached: an app it may depend on failed",
        };

    private string DeploymentText()
    {
        if (Deployment is null)
            return "";
        var replaced = Deployment.ReplacedServices is { Count: > 0 } r ? $", replaced {string.Join(", ", r)}" : "";
        return $" (deployment {Deployment.Id}, {Deployment.Status}{replaced})";
    }
}

/// <summary>Everything the per-resource flow needs.</summary>
/// <param name="Project">The project all the apps are in.</param>
/// <param name="Environment">The environment of the project.</param>
/// <param name="ComposeLayoutAppId">
/// The ID the Compose layout would give the AppHost's one app, or null when its name can't be an app's. A
/// multi-service app there stops the deploy.
/// </param>
/// <param name="Apps">One per resource, from <see cref="CaravanaComposeSplitter.Split"/>.</param>
/// <param name="Skip">Resources with <c>WithCaravanaSkipRedeploy</c>.</param>
/// <param name="Exclude">Resources with <c>WithCaravanaExclude</c> (not in <paramref name="Apps"/>).</param>
internal sealed record PerResourcePlan(
    string Project,
    string Environment,
    string? ComposeLayoutAppId,
    IReadOnlyList<ResourceApp> Apps,
    IReadOnlySet<string> Skip,
    IReadOnlySet<string> Exclude,
    bool Wait,
    TimeSpan Timeout,
    TimeSpan PollInterval,
    IReadOnlyDictionary<string, string> OriginHeaders,
    bool FailOnSuperseded = false
);

internal sealed record PerResourceResult(IReadOnlyList<AppOutcome> Outcomes, bool HasWarnings)
{
    /// <summary>A line per app, <c>name: what happened</c>.</summary>
    internal string Summary => string.Join("\n", Outcomes.Select(o => $"  {o.Name}: {o.Describe()}"));
}

/// <summary>
/// The deploy of one Caravana app per resource: refuse a layout switch that would leave data behind,
/// deploy the apps in <c>depends_on</c> waves (the apps of a wave at the same time), leave alone the apps
/// that are skipped or excluded, and say what is stale, shared or failed.
/// </summary>
internal sealed class CaravanaPerResourceFlow(CaravanaApiClient api, SecretRedactor redactor, ILogger logger)
{
    private const string TokenHint =
        "This layout needs a token that covers the whole project: a project deploy token (Caravana 0.27.0 or later; a "
        + "token for one app can't make the other apps). See \"The token\" in the README.";

    private readonly CaravanaDeployFlow _flow = new(api, redactor, logger);

    internal async Task<PerResourceResult> RunAsync(PerResourcePlan plan, CancellationToken ct)
    {
        var warned = false;
        void Warn(string message)
        {
            warned = true;
            logger.LogWarning("{Message}", redactor.Redact(message));
        }

        string IdOf(string name) => CaravanaPlace.AppId(plan.Project, plan.Environment, name);

        // Before anything is written: an older Caravana would not let the apps find each other by name.
        await _flow.CheckServerAsync(
            CaravanaVersions.MinForAppPerResource,
            "one Caravana app per resource",
            "With an older Caravana a resource with no ports, such as a database, is not found by its name.",
            plan.Apps.Select(BodyOf),
            ct
        );

        await RefuseLeftBehindComposeAppAsync(plan, ct);

        // A cycle is the AppHost's mistake: say so before the project is created or an app is sent.
        CaravanaComposeSplitter.Waves(plan.Apps);

        var placeIsGuaranteed = await _flow.EnsurePlaceAsync(plan.Project, plan.Environment, ct);

        IReadOnlyList<string> existing;
        try
        {
            existing = await api.ListAppsAsync(plan.Project, plan.Environment, ct);
        }
        catch (CaravanaApiException ex)
        {
            throw new CaravanaDeployException(
                $"Could not list the apps of project '{plan.Project}' and environment '{plan.Environment}': {ex.Describe()}"
                    + (ex.Status is 401 or 403 ? ". " + TokenHint : "")
            );
        }
        var existingNames = existing.ToHashSet(StringComparer.Ordinal);

        var outcomes = new Dictionary<string, AppOutcome>(StringComparer.Ordinal);

        // An app to leave alone is only left alone when it is there: asked for itself, so a long list
        // can't make an existing database look missing.
        var toDeploy = new List<ResourceApp>();
        foreach (var app in plan.Apps)
        {
            if (plan.Skip.Contains(app.Name) && await ExistsAsync(IdOf(app.Name), ct))
            {
                logger.LogInformation(
                    "Skipping app '{AppId}': it exists, and WithCaravanaSkipRedeploy leaves it as it is",
                    IdOf(app.Name)
                );
                outcomes[app.Name] = new AppOutcome(app.Name, AppOutcomeKind.Skipped);
            }
            else
            {
                toDeploy.Add(app);
            }
        }

        var excluded = new List<AppOutcome>();
        foreach (var name in plan.Exclude.Order(StringComparer.Ordinal))
        {
            string? detail = null;
            if (!existingNames.Contains(name))
            {
                detail = $"no app '{name}' exists";
                Warn(
                    $"WithCaravanaExclude on '{name}': no app '{name}' exists in project '{plan.Project}' and environment "
                        + $"'{plan.Environment}', so the resources that use it won't reach it."
                );
            }
            excluded.Add(new AppOutcome(name, AppOutcomeKind.Excluded, Detail: detail));
        }

        var known = plan.Apps.Select(a => a.Name).Concat(plan.Exclude).Concat(plan.Skip).ToHashSet(StringComparer.Ordinal);
        foreach (var stale in existing.Where(n => !known.Contains(n)))
            Warn(
                $"App '{stale}' is in project '{plan.Project}' and environment '{plan.Environment}', but the AppHost has no "
                    + "resource of that name any more. It was left as it is: delete it in Caravana if it is not needed."
            );

        // Skipped apps are out of the order: whatever waits for one doesn't wait for a deploy of it.
        var waves = CaravanaComposeSplitter.Waves(toDeploy);
        var failed = false;
        foreach (var wave in waves)
        {
            if (failed)
            {
                foreach (var app in wave)
                    outcomes[app.Name] = new AppOutcome(app.Name, AppOutcomeKind.NotReached);
                continue;
            }

            logger.LogInformation("Deploying {Apps}", string.Join(", ", wave.Select(a => $"'{a.Name}'")));
            var results = await Task.WhenAll(wave.Select(app => DeployOneAsync(plan, app, existingNames, placeIsGuaranteed, ct)));
            foreach (var outcome in results)
            {
                outcomes[outcome.Name] = outcome;
                failed |= outcome.Kind == AppOutcomeKind.Failed;
            }
        }

        var all = plan.Apps.Select(a => outcomes[a.Name]).Concat(excluded).ToList();

        if (failed)
        {
            var names = string.Join(", ", all.Where(o => o.Kind == AppOutcomeKind.Failed).Select(o => $"'{o.Name}'"));
            throw new CaravanaDeployException(
                redactor.Redact(
                    $"Deploying {names} failed, so the apps that come after it were not deployed. Apps already deployed stay as they are:\n"
                        + new PerResourceResult(all, warned).Summary
                        + (placeIsGuaranteed ? "" : "\n" + TokenHint)
                )
            );
        }

        foreach (var outcome in all.Where(o => o.Kind is AppOutcomeKind.Deployed or AppOutcomeKind.Unchanged))
            await WarnAboutConflictsAsync(IdOf(outcome.Name), Warn, ct);

        var result = new PerResourceResult(all, warned || all.Any(o => o.Deployment?.Warnings.Count > 0));
        logger.LogInformation("One app per resource, project '{Project}':\n{Summary}", plan.Project, redactor.Redact(result.Summary));
        return result;
    }

    private static ComposeRequest BodyOf(ResourceApp app) =>
        new(
            app.ComposeYaml,
            null,
            app.Overlay is null ? new Dictionary<string, ComposeOverlay>() : new Dictionary<string, ComposeOverlay> { [app.Name] = app.Overlay }
        );

    /// <summary>
    /// A volume belongs to its app and a domain to one app, so deploying per resource over a Compose app of the
    /// same AppHost would start with empty databases and refuse the domains. Stop before anything is written.
    /// </summary>
    private async Task RefuseLeftBehindComposeAppAsync(PerResourcePlan plan, CancellationToken ct)
    {
        if (plan.ComposeLayoutAppId is not { } composeAppId)
            return;

        AppInfo? app;
        try
        {
            app = await api.GetAppAsync(composeAppId, ct);
        }
        catch (CaravanaApiException ex) when (ex.Status == 403)
        {
            // The Compose layout's app is usually in project `default`, outside a token limited to this
            // project (a project deploy token, or a person with a role on this project only). Such a token
            // can't check it, and the deploy can't touch it either: say so, and go on. `token_scope` is a deploy
            // token outside its scope, which every CI run with a project deploy token hits: information, not a
            // warning. Any other 403 (a person without the right) means the check really couldn't run.
            logger.Log(
                ex.Code == "token_scope" ? LogLevel.Information : LogLevel.Warning,
                "Could not check app '{AppId}' (the token can't read it): if an earlier deploy of this AppHost made it as one "
                    + "Compose app, its data stays in it and the new apps start empty. See \"Switching from one Compose app\" "
                    + "in the README.",
                composeAppId
            );
            return;
        }
        catch (CaravanaApiException ex)
        {
            throw new CaravanaDeployException(
                $"Could not read app '{composeAppId}': {ex.Describe()}" + (ex.Status == 401 ? ". " + TokenHint : "")
            );
        }

        if (app is null || app.Services.Count <= 1)
            return;

        throw new CaravanaDeployException(
            $"App '{composeAppId}' is the one Compose app an earlier deploy of this AppHost made, with {app.Services.Count} services "
                + $"({string.Join(", ", app.Services)}). Deploying one app per resource next to it would leave its data and domains "
                + "behind: a volume belongs to its app, and a domain to one app. Nothing was sent. Follow \"Switching from one "
                + $"Compose app\" in the README: dump the data yourself, delete the app '{composeAppId}', deploy again, then load "
                + "the dump into the new apps. Or set Layout = Compose to keep deploying it as one app."
        );
    }

    private async Task<bool> ExistsAsync(string appId, CancellationToken ct)
    {
        try
        {
            return await api.GetAppAsync(appId, ct) is not null;
        }
        catch (CaravanaApiException ex)
        {
            throw new CaravanaDeployException(
                $"Could not read app '{appId}': {ex.Describe()}" + (ex.Status is 401 or 403 ? ". " + TokenHint : "")
            );
        }
    }

    private async Task<AppOutcome> DeployOneAsync(
        PerResourcePlan plan,
        ResourceApp app,
        HashSet<string> existingNames,
        bool placeIsGuaranteed,
        CancellationToken ct
    )
    {
        var deployPlan = new DeployPlan(
            plan.Project,
            plan.Environment,
            app.Name,
            BodyOf(app),
            plan.Wait,
            plan.Timeout,
            plan.PollInterval,
            plan.OriginHeaders,
            plan.FailOnSuperseded
        );

        try
        {
            var deployment = await _flow.DeployAndWaitAsync(deployPlan, placeIsGuaranteed, ct);
            var unchanged = existingNames.Contains(app.Name) && deployment.ReplacedServices is { Count: 0 };
            return new AppOutcome(app.Name, unchanged ? AppOutcomeKind.Unchanged : AppOutcomeKind.Deployed, deployment);
        }
        catch (CaravanaDeployException ex)
        {
            return new AppOutcome(app.Name, AppOutcomeKind.Failed, Detail: redactor.Redact(ex.Message));
        }
        catch (CaravanaApiException ex)
        {
            return new AppOutcome(app.Name, AppOutcomeKind.Failed, Detail: redactor.Redact(ex.Describe()));
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            return new AppOutcome(app.Name, AppOutcomeKind.Failed, Detail: $"Could not reach Caravana: {redactor.Redact(ex.Message)}");
        }
    }

    /// <summary>
    /// Two apps of the project can answer to the same name (a resource named like another app's). Caravana lists
    /// that on the app, and a name two services claim answers to neither of them.
    /// </summary>
    private async Task WarnAboutConflictsAsync(string appId, Action<string> warn, CancellationToken ct)
    {
        AppInfo? app;
        try
        {
            app = await api.GetAppAsync(appId, ct);
        }
        catch (CaravanaApiException ex)
        {
            warn($"Could not read app '{appId}' to check its names for conflicts: {ex.Describe()}");
            return;
        }

        foreach (var conflict in app?.Conflicts ?? [])
            warn(
                $"App '{appId}': its service '{conflict.Service}' and service '{conflict.OtherService}' of app '{conflict.OtherApp}' "
                    + $"both claim the name '{conflict.Name}', so it answers to neither of them. Rename one of the resources."
            );
    }
}
