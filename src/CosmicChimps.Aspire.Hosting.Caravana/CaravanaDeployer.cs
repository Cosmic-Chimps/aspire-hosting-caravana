using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Pipelines;
using CosmicChimps.Aspire.Hosting.Caravana.Models;
using Microsoft.Extensions.Logging;

namespace CosmicChimps.Aspire.Hosting.Caravana;

/// <summary>The deploy step: resolve, read what Aspire wrote, transform, deploy, wait.</summary>
internal static class CaravanaDeployer
{
    internal static async Task RunStepAsync(CaravanaResource resource, PipelineStepContext ctx)
    {
        var logger = ctx.Logger;
        var ct = ctx.CancellationToken;

        // Resolve everything first, then validate: the resolved properties are empty until this
        // runs, so validating first fails every deploy with "not set" for settings that are fine.
        await resource.ResolveConfigurationAsync(ct);
        Validate(resource, logger);

        var redactor = new SecretRedactor();
        redactor.Add(resource.Token);

        var composePath = FindComposePath(resource, ctx);
        var composeYaml = await File.ReadAllTextAsync(composePath, ct);
        var (envPath, envValues) = EnvFile.LoadFirst(Path.GetDirectoryName(composePath)!);
        logger.LogInformation(
            "Read {Compose} and {Env} ({Count} variables)",
            composePath,
            envPath ?? "no .env file",
            envValues.Count
        );

        if (resource.Layout == CaravanaLayout.AppPerResource)
        {
            await RunPerResourceAsync(resource, ctx, composeYaml, envValues, redactor);
            return;
        }

        var request = await BuildRequestAsync(resource, ctx.Model.Resources, composeYaml, envValues, logger, redactor, ct);
        var plan = new DeployPlan(
            resource.Project,
            resource.Environment,
            resource.AppName,
            request,
            resource.WaitForDeployment,
            resource.DeploymentTimeout,
            resource.PollInterval,
            OriginHeaders.From(Environment.GetEnvironmentVariable),
            resource.FailOnSuperseded
        );

        logger.LogInformation(
            "Deploying '{App}' to Caravana ({Services} services, {Secrets} secrets)",
            CaravanaPlace.AppId(plan.Project, plan.Environment, plan.AppName),
            request.Services.Count,
            request.Services.Values.Sum(s => s.Secrets?.Count ?? 0)
        );

        using var http = new HttpClient { BaseAddress = new Uri(resource.Url.TrimEnd('/') + "/") };
        var api = new CaravanaApiClient(http, resource.Token, redactor);

        await using var task = await ctx.ReportingStep.CreateTaskAsync($"Deploying to Caravana ({resource.Url})", ct);
        try
        {
            var deployment = await new CaravanaDeployFlow(api, redactor, logger).RunAsync(plan, ct);
            await task.CompleteAsync(
                $"Deployment {deployment.Id}: {deployment.Status}",
                deployment.Warnings.Count > 0 || deployment.Status == "superseded"
                    ? CompletionState.CompletedWithWarning
                    : CompletionState.Completed,
                ct
            );
        }
        catch (Exception ex) when (ex is CaravanaDeployException or HttpRequestException or TaskCanceledException)
        {
            await task.CompleteAsync(redactor.Redact(ex.Message), CompletionState.CompletedWithError, ct);
            throw ex is CaravanaDeployException ? ex : new CaravanaDeployException($"Could not reach Caravana: {redactor.Redact(ex.Message)}");
        }
    }

    /// <summary>
    /// The step with <see cref="CaravanaLayout.AppPerResource"/>: the same transform, then one app per service.
    /// Every check that can fail before a write runs first.
    /// </summary>
    private static async Task RunPerResourceAsync(
        CaravanaResource resource,
        PipelineStepContext ctx,
        string composeYaml,
        Dictionary<string, string> envValues,
        SecretRedactor redactor
    )
    {
        var logger = ctx.Logger;
        var ct = ctx.CancellationToken;

        var plan = await BuildPerResourcePlanAsync(resource, ctx.Model.Resources, composeYaml, envValues, logger, redactor, ct);

        logger.LogInformation(
            "Deploying {Apps} apps to Caravana, one per resource, in project '{Project}' and environment '{Environment}' ({Secrets} secrets)",
            plan.Apps.Count,
            plan.Project,
            plan.Environment,
            plan.Apps.Sum(a => a.Overlay?.Secrets?.Count ?? 0)
        );

        using var http = new HttpClient { BaseAddress = new Uri(resource.Url.TrimEnd('/') + "/") };
        var api = new CaravanaApiClient(http, resource.Token, redactor);

        await using var task = await ctx.ReportingStep.CreateTaskAsync($"Deploying to Caravana ({resource.Url})", ct);
        try
        {
            var result = await new CaravanaPerResourceFlow(api, redactor, logger).RunAsync(plan, ct);
            await task.CompleteAsync(
                CompletionText(result),
                result.HasWarnings ? CompletionState.CompletedWithWarning : CompletionState.Completed,
                ct
            );
        }
        catch (Exception ex) when (ex is CaravanaDeployException or HttpRequestException or TaskCanceledException)
        {
            await task.CompleteAsync(redactor.Redact(ex.Message), CompletionState.CompletedWithError, ct);
            throw ex is CaravanaDeployException ? ex : new CaravanaDeployException($"Could not reach Caravana: {redactor.Redact(ex.Message)}");
        }
    }

    /// <summary>
    /// Transforms what Aspire wrote, splits it into one app per service and checks every name: all that can
    /// fail before anything is sent to Caravana.
    /// </summary>
    internal static async Task<PerResourcePlan> BuildPerResourcePlanAsync(
        CaravanaResource resource,
        IEnumerable<IResource> resources,
        string composeYaml,
        Dictionary<string, string> envValues,
        ILogger logger,
        SecretRedactor redactor,
        CancellationToken ct
    )
    {
        var (request, settings) = await BuildAsync(resource, resources, composeYaml, envValues, logger, redactor, ct);
        var apps = CaravanaComposeSplitter.Split(request.Compose, request.Services);

        var problems = ValidateApps(resource.Project, resource.Environment, apps.Select(a => a.Name));
        if (problems.Count > 0)
            throw new CaravanaDeployException("Invalid Caravana settings:" + string.Concat(problems.Select(p => "\n  - " + p)));

        return new PerResourcePlan(
            resource.Project,
            resource.Environment,
            ComposeLayoutAppId(resource),
            apps,
            settings.Where(kv => kv.Value.SkipRedeploy).Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal),
            settings.Where(kv => kv.Value.Exclude).Select(kv => kv.Key).ToHashSet(StringComparer.Ordinal),
            resource.WaitForDeployment,
            resource.DeploymentTimeout,
            resource.PollInterval,
            OriginHeaders.From(Environment.GetEnvironmentVariable),
            resource.FailOnSuperseded
        );
    }

    /// <summary><c>4 apps: 2 deployed, 1 unchanged, 1 skipped</c>: how many of each outcome there was.</summary>
    internal static string CompletionText(PerResourceResult result)
    {
        var counts = result
            .Outcomes.GroupBy(o => o.Kind)
            .OrderBy(g => g.Key)
            .Select(g => $"{g.Count()} {KindText(g.Key)}");
        return $"{result.Outcomes.Count} apps: {string.Join(", ", counts)}";

        static string KindText(AppOutcomeKind kind) =>
            kind == AppOutcomeKind.NotReached ? "not reached" : kind.ToString().ToLowerInvariant();
    }

    /// <summary>
    /// The ID of the one app the Compose layout would make of this AppHost, or null when its project, environment
    /// or name can't make an app ID (then no such app exists).
    /// </summary>
    internal static string? ComposeLayoutAppId(CaravanaResource resource) =>
        CaravanaPlace.Validate(resource.ComposeLayoutProject, resource.Environment, resource.AppName).Count > 0
            ? null
            : CaravanaPlace.AppId(resource.ComposeLayoutProject, resource.Environment, resource.AppName);

    /// <summary>
    /// What stops a resource from being an app of its own: a name Caravana doesn't take, or an app ID that, with
    /// the service's name, is longer than the 63 characters Caravana allows. Empty when all are fine.
    /// </summary>
    internal static IReadOnlyList<string> ValidateApps(string project, string environment, IEnumerable<string> names)
    {
        var problems = new List<string>();
        foreach (var name in names)
        {
            if (!CaravanaPlace.IsValidName(name))
            {
                problems.Add(
                    $"Resource '{name}' can't be an app of its own: its name is not a Caravana name (lowercase letters, numbers and "
                        + "single dashes, at most 63 characters). Rename the resource."
                );
                continue;
            }

            // The app's one service is named after the resource: the app ID, a dash and that name must fit.
            var appId = CaravanaPlace.AppId(project, environment, name);
            var length = appId.Length + 1 + name.Length;
            if (length > CaravanaPlace.MaxAppAndServiceLength)
                problems.Add(
                    $"Resource '{name}' makes an app ID and service name {length} characters long ('{appId}' and '{name}'); "
                        + $"Caravana allows {CaravanaPlace.MaxAppAndServiceLength}. Shorten the resource's name, the project's or the environment's."
                );
        }
        return problems;
    }

    /// <summary>
    /// Resolves the secrets, transforms what Aspire wrote and makes the request. A provider secret's
    /// stand-in replaces whatever value the .env file holds for it, and no real value is read for it.
    /// </summary>
    internal static async Task<ComposeRequest> BuildRequestAsync(
        CaravanaResource resource,
        IEnumerable<IResource> resources,
        string composeYaml,
        Dictionary<string, string> envValues,
        ILogger logger,
        SecretRedactor redactor,
        CancellationToken ct
    ) => (await BuildAsync(resource, resources, composeYaml, envValues, logger, redactor, ct)).Request;

    private static async Task<(ComposeRequest Request, Dictionary<string, CaravanaServiceSettings> Settings)> BuildAsync(
        CaravanaResource resource,
        IEnumerable<IResource> resources,
        string composeYaml,
        Dictionary<string, string> envValues,
        ILogger logger,
        SecretRedactor redactor,
        CancellationToken ct
    )
    {
        var resourceList = resources.ToList();

        var providerSecrets = await ResolveProviderSecretsAsync(resourceList, ct);
        redactor.Add(providerSecrets.Select(p => p.Sentinel));
        foreach (var provider in providerSecrets)
            envValues[EnvName(provider.ParameterName)] = provider.Sentinel;

        var secrets = await ResolveSecretsAsync(resourceList, envValues, ct);
        redactor.Add(secrets.Values);

        var settings = await CollectSettingsAsync(resource, ct);

        var transformed = CaravanaComposeTransformer.Transform(
            new TransformInput(
                composeYaml,
                envValues,
                secrets,
                resource.DeployDashboard,
                settings,
                providerSecrets,
                AppPerResource: resource.Layout == CaravanaLayout.AppPerResource
            )
        );
        foreach (var warning in transformed.Warnings)
            logger.LogWarning("{Warning}", redactor.Redact(warning));
        if (!transformed.Success)
            throw new CaravanaDeployException(
                "The Compose file can't be sent to Caravana:" + string.Concat(transformed.Errors.Select(e => "\n  - " + redactor.Redact(e)))
            );

        var request = new ComposeRequest(
            transformed.Compose!,
            string.IsNullOrWhiteSpace(resource.DisplayName) ? null : resource.DisplayName,
            transformed.Services
        );
        return (request, settings);
    }

    /// <summary>
    /// The parameters marked with <c>AsCaravanaProviderSecret</c>. Each must hold its stand-in: if Aspire
    /// gives it any other value, the real value was read, and the deploy stops before it can travel.
    /// </summary>
    internal static async Task<List<ProviderSecret>> ResolveProviderSecretsAsync(
        IEnumerable<IResource> resources,
        CancellationToken ct
    )
    {
        var found = new List<ProviderSecret>();
        foreach (var parameter in resources.OfType<ParameterResource>())
        {
            if (parameter.Annotations.OfType<CaravanaProviderSecretAnnotation>().FirstOrDefault() is not { } mark)
                continue;

            string? value = null;
            try
            {
                value = await parameter.GetValueAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Not publishing, or not initialised: the stand-in is the value either way.
            }
            if (value is not null && value != mark.Sentinel)
                throw new CaravanaDeployException(
                    $"Parameter '{parameter.Name}' is a reference to a secret provider (AsCaravanaProviderSecret), but Aspire gave it "
                        + "another value. Nothing was sent: the publisher never sends a value for such a parameter. "
                        + "Run this as a deploy or publish (not while the AppHost runs locally)."
                );

            found.Add(new ProviderSecret(parameter.Name, mark.Provider, mark.Path, mark.Sentinel));
        }
        return found;
    }

    internal static void Validate(CaravanaResource resource, ILogger logger)
    {
        var perResource = resource.Layout == CaravanaLayout.AppPerResource;
        var problems = new List<string>(
            perResource
                ? CaravanaPlace.ValidatePlace(resource.Project, resource.Environment)
                : CaravanaPlace.Validate(resource.Project, resource.Environment, resource.AppName)
        );

        if (perResource)
        {
            if (!CaravanaPlace.IsValidName(resource.Project) && resource.Project == resource.DefaultAppName)
                problems.Add("The project defaults to the name given to PublishToCaravana with Layout = AppPerResource: set Project to a Caravana name.");
            if (resource.AppNameSource is not null)
                problems.Add(
                    "AppName is not used with Layout = AppPerResource: each app is named after its resource. "
                        + "Remove AppName, or use Layout = Compose."
                );
            if (resource.DisplayName.Length > 0)
                logger.LogWarning(
                    "DisplayName is ignored with Layout = AppPerResource: each app is shown under its resource's name."
                );
        }

        if (!Uri.TryCreate(resource.Url, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https"))
            problems.Add("Url must be an absolute http(s) address such as https://caravana.example.com.");
        else if (url.Scheme == "http" && !url.IsLoopback)
            logger.LogWarning("Caravana's address is plain http: the token travels unencrypted.");

        if (problems.Count > 0)
            throw new CaravanaDeployException("Invalid Caravana settings:" + string.Concat(problems.Select(p => "\n  - " + p)));
    }

    private static string FindComposePath(CaravanaResource resource, PipelineStepContext ctx)
    {
        var candidates = new List<string>();

        // Where Aspire says it wrote the Compose environment's output, when it can say.
        try
        {
            var output = ctx.Services.GetService(typeof(IPipelineOutputService)) as IPipelineOutputService;
            if (output is not null)
                candidates.Add(Path.Combine(output.GetOutputDirectory(resource.ComposeEnvironment), "docker-compose.yaml"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            ctx.Logger.LogDebug("The pipeline could not name the output directory: {Error}", ex.Message);
        }

        var root = Path.Combine(Directory.GetCurrentDirectory(), "aspire-output");
        candidates.Add(Path.Combine(root, resource.ComposeEnvironment.Name, "docker-compose.yaml"));
        candidates.Add(Path.Combine(root, "docker-compose.yaml"));
        candidates.Add(Path.Combine(root, "docker-compose.yml"));

        foreach (var path in candidates)
        {
            ctx.Logger.LogDebug("Looking for the Compose file at {Path}", path);
            if (File.Exists(path))
                return path;
        }

        throw new CaravanaDeployException(
            "Could not find docker-compose.yaml. Looked at:" + string.Concat(candidates.Select(c => "\n  " + c))
        );
    }

    /// <summary>
    /// The secret parameters, by the name Aspire gives them in the .env file (<c>cache-password</c>
    /// becomes <c>CACHE_PASSWORD</c>), with their values: the .env file's, else the parameter's own.
    /// </summary>
    internal static async Task<Dictionary<string, string>> ResolveSecretsAsync(
        IEnumerable<IResource> resources,
        IReadOnlyDictionary<string, string> envValues,
        CancellationToken ct
    )
    {
        var secrets = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var parameter in resources.OfType<ParameterResource>().Where(p => p.Secret))
        {
            // A provider secret has no value here: its stand-in is handled apart.
            if (parameter.Annotations.OfType<CaravanaProviderSecretAnnotation>().Any())
                continue;

            var key = EnvName(parameter.Name);
            if (envValues.TryGetValue(key, out var fromEnv) && fromEnv.Length > 0)
            {
                secrets[key] = fromEnv;
                continue;
            }

            try
            {
                var value = await parameter.GetValueAsync(ct);
                if (!string.IsNullOrEmpty(value))
                    secrets[key] = value;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // A secret nobody can read isn't in the file either, or the missing-variable check says so.
            }
        }
        return secrets;
    }

    internal static string EnvName(string parameterName) => parameterName.ToUpperInvariant().Replace('-', '_');

    /// <summary>The per-resource settings, with domain hosts resolved.</summary>
    internal static async Task<Dictionary<string, CaravanaServiceSettings>> CollectSettingsAsync(
        CaravanaResource resource,
        CancellationToken ct
    )
    {
        var settings = new Dictionary<string, CaravanaServiceSettings>(StringComparer.Ordinal);
        CaravanaServiceSettings For(string name) =>
            settings.TryGetValue(name, out var s) ? s : settings[name] = new CaravanaServiceSettings();

        foreach (var annotation in resource.Annotations.OfType<CaravanaServiceAnnotation>())
        {
            var s = For(annotation.ServiceName);
            switch (annotation)
            {
                case CaravanaDomainAnnotation d:
                    var host = (await d.Host.GetValueAsync(ct))?.Trim();
                    if (string.IsNullOrEmpty(host))
                        throw new CaravanaDeployException(
                            $"The domain of '{d.ServiceName}' ({d.Host}) resolved to an empty value."
                        );
                    if (host.Contains('/') || host.Contains(':') || host.Contains(' '))
                        throw new CaravanaDeployException(
                            $"The domain of '{d.ServiceName}' ({d.Host}) must be a host name such as shop.example.com, not an address."
                        );
                    s.Domains.Add((host.ToLowerInvariant(), d.Port));
                    break;
                case CaravanaHealthAnnotation h:
                    s.HasHealth = true;
                    s.HealthPath = h.Path;
                    s.HealthPort = h.Port;
                    break;
                case CaravanaBackupAnnotation b:
                    s.BackupEngine = b.Engine;
                    s.BackupSchedule = b.Schedule;
                    s.BackupKeep = b.Keep;
                    break;
                case CaravanaRestoreAnnotation x:
                    s.RestoreFrom = x.From;
                    s.RestoreSchedule = x.Schedule;
                    break;
                case CaravanaIdentityAnnotation i:
                    if (s.Identities.Any(x => x.Name == i.Name))
                        throw new CaravanaDeployException(
                            $"'{i.ServiceName}' has two identities named '{i.Name}': each WithCaravanaIdentity needs its own name."
                        );
                    if (s.Identities.Count >= CaravanaResourceExtensions.MaxIdentities)
                        throw new CaravanaDeployException(
                            $"'{i.ServiceName}' has more than {CaravanaResourceExtensions.MaxIdentities} identities: Caravana allows {CaravanaResourceExtensions.MaxIdentities} per service."
                        );
                    s.Identities.Add(new OverlayIdentity(i.Name, i.Audience, i.TtlSeconds));
                    break;
                case CaravanaMemoryAnnotation m:
                    s.ReservedMB = m.ReservedMB;
                    s.MaxMB = m.MaxMB;
                    break;
                case CaravanaExcludeAnnotation:
                    s.Exclude = true;
                    break;
                case CaravanaSkipRedeployAnnotation:
                    s.SkipRedeploy = true;
                    break;
            }
        }
        if (resource.Layout == CaravanaLayout.Compose)
        {
            foreach (var (name, s) in settings)
                if (s.SkipRedeploy)
                    throw new CaravanaDeployException(
                        $"'{name}' has WithCaravanaSkipRedeploy, which applies only to Layout = AppPerResource: one Compose app "
                            + "can't skip one of its services. Nothing was sent. Use WithCaravanaExclude to leave the service out "
                            + "of the app, or switch the layout."
                    );
        }
        // A scheduled restore is part of the service's backup policy in Caravana, so it needs one.
        foreach (var (name, s) in settings)
            if (s.RestoreFrom is not null && s.BackupEngine is null)
                throw new CaravanaDeployException(
                    $"'{name}' has WithCaravanaScheduledRestore but no WithCaravanaBackup: a scheduled restore restores one of the service's backups."
                );
        return settings;
    }
}
