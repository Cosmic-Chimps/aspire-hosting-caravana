using System.Diagnostics;
using CosmicChimps.Aspire.Hosting.Caravana.Models;
using Microsoft.Extensions.Logging;

namespace CosmicChimps.Aspire.Hosting.Caravana;

/// <summary>A deploy the publisher gave up on, with the reason to show. Never holds a secret.</summary>
internal sealed class CaravanaDeployException(string message) : Exception(message);

internal sealed record DeployPlan(
    string Project,
    string Environment,
    string AppName,
    ComposeRequest Body,
    bool Wait,
    TimeSpan Timeout,
    TimeSpan PollInterval,
    IReadOnlyDictionary<string, string> OriginHeaders,
    bool FailOnSuperseded = false
);

/// <summary>
/// The deploy: make sure the project and environment exist, create or update the app from the
/// Compose request, and wait for the deployment.
/// </summary>
internal sealed class CaravanaDeployFlow(CaravanaApiClient api, SecretRedactor redactor, ILogger logger)
{
    /// <summary>How many times a superseded deployment's successor is itself superseded before the step stops following.</summary>
    private const int MaxSupersedeHops = 5;

    internal async Task<DeploymentInfo> RunAsync(DeployPlan plan, CancellationToken ct)
    {
        // Before anything is written: an older Caravana refuses fields it doesn't know without naming the release.
        await CheckServerAsync(null, null, null, [plan.Body], ct);

        var placeIsGuaranteed = await EnsurePlaceAsync(plan.Project, plan.Environment, ct);

        return await DeployAndWaitAsync(plan, placeIsGuaranteed, ct);
    }

    /// <summary>
    /// Creates or updates the app from the plan's Compose request and, when the plan says so, waits for the
    /// deployment (following a superseded one). The project and environment must exist: see
    /// <see cref="EnsurePlaceAsync"/>, whose answer is <paramref name="placeIsGuaranteed"/>.
    /// </summary>
    internal async Task<DeploymentInfo> DeployAndWaitAsync(DeployPlan plan, bool placeIsGuaranteed, CancellationToken ct)
    {
        var appId = CaravanaPlace.AppId(plan.Project, plan.Environment, plan.AppName);

        var accepted = await DeployAsync(plan, appId, placeIsGuaranteed, ct);
        logger.LogInformation(
            "Caravana accepted the deploy of app '{AppId}' (deployment {Id})",
            appId,
            accepted.Deployment.Id
        );

        if (!plan.Wait)
        {
            LogWarnings(accepted.Deployment);
            return accepted.Deployment;
        }

        var waitTime = Stopwatch.StartNew();
        var waiter = new CaravanaDeploymentWaiter(api, logger, plan.PollInterval);
        var outcome = await waiter.WaitAsync(accepted.Location, accepted.Deployment, plan.Timeout, ct);
        var final = outcome.Deployment ?? accepted.Deployment;
        LogWarnings(final);

        switch (outcome.Kind)
        {
            case DeploymentOutcomeKind.Healthy:
                logger.LogInformation("App '{AppId}' is healthy (deployment {Id})", appId, final.Id);
                return final;

            case DeploymentOutcomeKind.TimedOut:
                throw new CaravanaDeployException(
                    $"Deployment {final.Id} of app '{appId}' was still {final.Status} after "
                        + $"{plan.Timeout.TotalMinutes:0.#} minutes. It may still finish: check it in Caravana."
                );

            default:
                var reason = string.IsNullOrWhiteSpace(final.Error) ? "no reason given" : redactor.Redact(final.Error);
                var failure = $"Deployment {final.Id} of app '{appId}' {final.Status}: {reason}";

                if (outcome.Kind != DeploymentOutcomeKind.Superseded)
                    throw new CaravanaDeployException(failure);

                return await FollowSupersededAsync(plan, appId, final, failure, waiter, waitTime, ct);
        }
    }

    /// <summary>
    /// A request with secret references or templates needs a Caravana that reads them: its API answers
    /// 200 to an unknown field and drops it, which would leave the secret with no value. So the version is
    /// read first (from <c>GET /v1/health</c>, no token needed) and the deploy refused when it is too old.
    /// A <c>dev</c> build can't be told: it is allowed, with a warning. The check takes the strictest of what
    /// the <paramref name="bodies"/> need and of the caller's own need (<paramref name="extraMinimum"/>,
    /// described by <paramref name="extraWhat"/> and the harm named in <paramref name="extraConsequence"/>); it
    /// reads nothing when nothing needs a version.
    /// </summary>
    internal async Task CheckServerAsync(
        Version? extraMinimum,
        string? extraWhat,
        string? extraConsequence,
        IEnumerable<ComposeRequest> bodies,
        CancellationToken ct
    )
    {
        const string IgnoredSecret = "An older Caravana would ignore it and leave the secret without a value.";

        var needs = new List<(Version Minimum, string What, string Consequence)>();
        foreach (var body in bodies)
        {
            if (RequiredVersion(body) is ({ } bodyMinimum, var bodyWhat))
                needs.Add((bodyMinimum, bodyWhat, IgnoredSecret));
        }
        if (extraMinimum is not null)
            needs.Add((extraMinimum, extraWhat ?? "this", extraConsequence ?? "An older Caravana would not understand it."));
        if (needs.Count == 0)
            return;

        var (minimum, what, consequence) = needs.MaxBy(n => n.Minimum);

        string? running;
        try
        {
            running = await api.GetVersionAsync(ct);
        }
        catch (Exception ex) when (ex is CaravanaApiException or HttpRequestException)
        {
            var text = ex is CaravanaApiException apiError ? apiError.Describe() : ex.Message;
            throw new CaravanaDeployException(
                $"This deploy sends {what}, so the publisher has to know Caravana's version first, and could not read it "
                    + $"({redactor.Redact(text)}). Nothing was sent."
            );
        }

        if (!CaravanaVersions.TryParse(running, out _))
        {
            logger.LogWarning(
                "Caravana reports the version '{Version}', which can't be compared: assuming it supports {What}.",
                redactor.Redact(running),
                what
            );
            return;
        }

        if (!CaravanaVersions.IsAtLeast(running, minimum))
            throw new CaravanaDeployException(
                $"This deploy sends {what}, which needs Caravana {minimum} or later; this one is {redactor.Redact(running)}. "
                    + $"{consequence} Nothing was sent: update Caravana first."
            );
    }

    /// <summary>The oldest Caravana that understands the request, and what in it needs that, or null when any does.</summary>
    internal static (Version? Minimum, string What) RequiredVersion(ComposeRequest body)
    {
        var secrets = body.Services.Values.SelectMany(s => s.Secrets ?? []).ToList();
        if (secrets.Any(s => s.Template is not null || s.Refs is not null))
            return (CaravanaVersions.MinForSecretTemplates, "secret templates");
        if (secrets.Any(s => s.From is not null))
            return (CaravanaVersions.MinForProviderReferences, "secrets read from a secret provider");
        return (null, "");
    }

    /// <summary>
    /// Caravana supersedes a deployment as soon as the newer one is registered, so the newer one is usually
    /// still in progress: wait for it (and for what supersedes it in turn, a few hops at most) within the time
    /// the step has left, then judge it. The step passes, with a warning, only when the newest is healthy.
    /// </summary>
    private async Task<DeploymentInfo> FollowSupersededAsync(
        DeployPlan plan,
        string appId,
        DeploymentInfo superseded,
        string failure,
        CaravanaDeploymentWaiter waiter,
        Stopwatch waitTime,
        CancellationToken ct
    )
    {
        var current = superseded;
        for (var hops = 0; ; hops++)
        {
            var (newer, unread) = await FindNewerAsync(appId, current, ct);
            if (newer is null)
                throw new CaravanaDeployException($"{failure}. {unread}");
            current = newer;

            if (plan.FailOnSuperseded)
                throw new CaravanaDeployException($"{failure}. Superseded by {Describe(current)}, now {current.Status}.");

            if (!current.IsFinal)
            {
                try
                {
                    var location = CaravanaApiClient.DeploymentPath(appId, current.Id);
                    var outcome = await waiter.WaitAsync(location, current, plan.Timeout - waitTime.Elapsed, ct);
                    current = outcome.Deployment ?? current;
                    if (outcome.Kind == DeploymentOutcomeKind.TimedOut)
                        throw new CaravanaDeployException(
                            $"{failure}. Superseded by {Describe(current)}, still {current.Status} when the wait ended: "
                                + "check the app in Caravana."
                        );
                }
                catch (Exception ex) when (ex is CaravanaApiException or HttpRequestException)
                {
                    var text = ex is CaravanaApiException apiError ? apiError.Describe() : ex.Message;
                    throw new CaravanaDeployException(
                        $"{failure}. The newer deployment could not be read ({redactor.Redact(text)}): check the app in Caravana."
                    );
                }
            }

            if (current.Status == "superseded" && hops < MaxSupersedeHops)
                continue; // something newer replaced it in turn: follow the chain to the newest

            if (current.Status != "healthy")
                throw new CaravanaDeployException(
                    $"{failure}. Superseded by {Describe(current)}, now {current.Status}: the app is not healthy."
                );

            logger.LogWarning(
                "Deployment {Id} of app '{AppId}' was superseded by {By}, now healthy",
                superseded.Id,
                appId,
                Describe(current)
            );
            return superseded;
        }
    }

    /// <summary>
    /// The deployment that replaced <paramref name="superseded"/>: the app's newest one. Either it, or why it
    /// could not be found.
    /// </summary>
    private async Task<(DeploymentInfo? Newer, string Problem)> FindNewerAsync(
        string appId,
        DeploymentInfo superseded,
        CancellationToken ct
    )
    {
        try
        {
            var deployments = await api.ListDeploymentsAsync(appId, 20, ct);
            var newest = deployments.FirstOrDefault();
            return newest is null || newest.Id == superseded.Id
                ? (null, "No newer deployment was found to say what replaced it: check the app in Caravana.")
                : (newest, "");
        }
        catch (Exception ex) when (ex is CaravanaApiException or HttpRequestException)
        {
            var text = ex is CaravanaApiException apiError ? apiError.Describe() : ex.Message;
            return (null, $"The newer deployment could not be read ({redactor.Redact(text)}): check the app in Caravana.");
        }
    }

    /// <summary><c>deployment d2 (v3, from the console)</c>: which deployment it is and where it came from.</summary>
    private string Describe(DeploymentInfo deployment)
    {
        var details = new List<string>();
        if (deployment.JobVersion is { } version)
            details.Add($"v{version}");
        details.Add(Source(deployment));
        return redactor.Redact($"deployment {deployment.Id} ({string.Join(", ", details)})");
    }

    private static string Source(DeploymentInfo deployment)
    {
        // Origin is what CI sent in the Caravana-Origin-* headers; it wins over the trigger.
        if (deployment.Origin is { } origin)
        {
            var commit = origin.Commit is { Length: > 0 } c ? c[..Math.Min(7, c.Length)] : null;
            return commit is null ? "from CI" : $"from CI {commit}";
        }

        return deployment.Trigger switch
        {
            "console" => "from the console",
            "manual" => "by the API",
            "webhook" => "by a webhook",
            { Length: > 0 } other => $"trigger {other}",
            _ => "origin unknown",
        };
    }

    /// <summary>
    /// Creates the project and environment when they are missing. A deploy token can't even read projects
    /// (403): then they are assumed to exist, and the answer to the deploy says if they don't.
    /// </summary>
    /// <returns>True when the project and environment are known to exist.</returns>
    internal async Task<bool> EnsurePlaceAsync(string project, string environment, CancellationToken ct)
    {
        if (project == CaravanaPlace.DefaultProject && environment == CaravanaPlace.DefaultEnvironment)
            return true; // every installation has them

        try
        {
            var existing = await api.GetProjectAsync(project, ct);
            if (existing is null)
            {
                logger.LogInformation("Creating project '{Project}'", project);
                await api.CreateProjectAsync(project, null, ct);
                // A new project starts with `production`.
                if (environment != CaravanaPlace.DefaultEnvironment)
                {
                    logger.LogInformation("Creating environment '{Environment}'", environment);
                    await api.CreateEnvironmentAsync(project, environment, ct);
                }
            }
            else if (!existing.Environments.Contains(environment))
            {
                logger.LogInformation("Creating environment '{Environment}' in project '{Project}'", environment, project);
                await api.CreateEnvironmentAsync(project, environment, ct);
            }
            return true;
        }
        catch (CaravanaApiException ex) when (ex.Status == 403)
        {
            logger.LogInformation(
                "The token can't read or create projects (a deploy token?). Assuming project '{Project}' and "
                    + "environment '{Environment}' exist.",
                project,
                environment
            );
            return false;
        }
        catch (CaravanaApiException ex)
        {
            throw new CaravanaDeployException($"Could not prepare project '{project}' and environment '{environment}': {ex.Describe()}");
        }
    }

    private async Task<AcceptedDeployment> DeployAsync(DeployPlan plan, string appId, bool placeIsGuaranteed, CancellationToken ct)
    {
        // Two tries: the app can change between the read and the write (another deploy, the console),
        // and then the revision we hold is stale. One re-read settles it; a second conflict is real.
        for (var attempt = 0; ; attempt++)
        {
            AppInfo? app;
            try
            {
                app = await api.GetAppAsync(appId, ct);
            }
            catch (CaravanaApiException ex)
            {
                throw new CaravanaDeployException($"Could not read app '{appId}': {ex.Describe()}");
            }

            logger.LogInformation(
                app is null ? "Creating app '{AppId}'" : "Updating app '{AppId}'",
                appId
            );

            try
            {
                return await api.DeployComposeAsync(appId, plan.Body, app?.Revision, plan.OriginHeaders, ct);
            }
            catch (CaravanaApiException ex) when (attempt == 0 && ex.Code is "app_changed" or "app_exists")
            {
                logger.LogInformation("The app changed while deploying ({Code}); reading it again", ex.Code);
            }
            catch (CaravanaApiException ex)
            {
                throw new CaravanaDeployException(Explain(ex, plan, placeIsGuaranteed));
            }
        }
    }

    private static string Explain(CaravanaApiException ex, DeployPlan plan, bool placeIsGuaranteed)
    {
        var text = ex.Describe();
        switch (ex.Code)
        {
            case "project_not_found" or "environment_not_found" when !placeIsGuaranteed:
                return $"{text}. This token can't create projects or environments (it looks like a deploy token): "
                    + $"create project '{plan.Project}' and environment '{plan.Environment}' in Caravana first, "
                    + "or deploy with a full API token.";
            case "image_not_found" or "registry_auth_failed":
                return $"{text}. If the image is private, Caravana needs credentials for that registry "
                    + "(Settings > Registries).";
            case "not_allowed" when IsSecretReferenceField(ex.Field):
                return $"{text}. A deploy token for one environment may only use the secret references that apps of "
                    + $"environment '{plan.Environment}' already have. Deploy once with a token for the whole project "
                    + $"'{plan.Project}' (or your own token) to bring this reference in; after that the environment's "
                    + "token can deploy it.";
            case "no_backup_destination":
                return $"{text}. A service has a backup policy, but Caravana has no backup destination "
                    + "(Settings > Backup destination).";
            default:
                return text;
        }
    }

    /// <summary>
    /// <c>services[0].secrets[1].from</c> or <c>services[0].secrets[1].refs.pw</c>: the field Caravana 0.27.0 names
    /// when a token for one environment brings a secret reference that environment's apps don't have yet.
    /// </summary>
    internal static bool IsSecretReferenceField(string? field) =>
        field is not null
        && field.Contains(".secrets[", StringComparison.Ordinal)
        && (field.EndsWith(".from", StringComparison.Ordinal) || field.Contains(".refs.", StringComparison.Ordinal));

    private void LogWarnings(DeploymentInfo deployment)
    {
        foreach (var warning in deployment.Warnings)
        {
            var where = string.IsNullOrEmpty(warning.Field) ? "" : $" ({redactor.Redact(warning.Field)})";
            logger.LogWarning("Caravana warning{Where}: {Message}", where, redactor.Redact(warning.Message));
        }
    }
}
