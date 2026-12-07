using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using CosmicChimps.Aspire.Hosting.Caravana.Models;
using Xunit;

namespace CosmicChimps.Aspire.Hosting.Caravana.Tests;

/// <summary>What the deploy step makes of an AppHost with one app per resource, before anything is sent.</summary>
public class PerResourceDeployerTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private const string RealValue = "real-db-password-from-config";

    private static string BananaCompose() =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "banana-docker-compose.yaml"));

    private static async Task<(IDistributedApplicationBuilder Builder, IResourceBuilder<CaravanaResource> Caravana)> AppHost(
        string name,
        Action<CaravanaSettings>? configure = null
    )
    {
        var builder = DistributedApplication.CreateBuilder(["--operation", "publish"]);
        builder.Configuration["Parameters:db-password"] = RealValue;
        builder.AddParameter("db-password", secret: true).AsCaravanaProviderSecret("bella-prod", "DB_PASSWORD");
        var caravana = builder.PublishToCaravana(
            name,
            s =>
            {
                s.Url = "https://c.example.com";
                s.Token = "cvat_test-token";
                s.Layout = CaravanaLayout.AppPerResource;
                configure?.Invoke(s);
            }
        );
        await caravana.Resource.ResolveConfigurationAsync(Ct);
        return (builder, caravana);
    }

    private static Task<(IDistributedApplicationBuilder Builder, IResourceBuilder<CaravanaResource> Caravana)> AppHost(
        Action<CaravanaSettings>? configure = null
    ) => AppHost("banana", configure);

    private static Dictionary<string, string> Env() => new() { ["API_IMAGE"] = "ghcr.io/acme/api:1", ["DB_PASSWORD"] = RealValue };

    private static Task<PerResourcePlan> Plan(IDistributedApplicationBuilder builder, IResourceBuilder<CaravanaResource> caravana, ListLogger? log = null) =>
        CaravanaDeployer.BuildPerResourcePlanAsync(caravana.Resource, builder.Resources, BananaCompose(), Env(), log ?? new ListLogger(), new SecretRedactor(), Ct);

    [Fact]
    public async Task EveryServiceBecomesAnApp_InTheProjectNamedAfterTheAppHost()
    {
        var (builder, caravana) = await AppHost();

        var plan = await Plan(builder, caravana);

        Assert.Equal("banana", plan.Project);
        Assert.Equal("production", plan.Environment);
        Assert.Equal(["postgres", "keycloak", "api"], plan.Apps.Select(a => a.Name));
        Assert.Empty(plan.Skip);
        Assert.Empty(plan.Exclude);
        Assert.True(plan.Wait);
    }

    [Fact]
    public async Task TheComposeLayoutsId_IsTheDefaultProjectsAppNamedAfterTheAppHost()
    {
        var (builder, caravana) = await AppHost();

        Assert.Equal("banana", (await Plan(builder, caravana)).ComposeLayoutAppId);

        var (builder2, caravana2) = await AppHost(s =>
        {
            s.Project = "store";
            s.Environment = "staging";
        });
        Assert.Equal("store--staging--banana", (await Plan(builder2, caravana2)).ComposeLayoutAppId);
    }

    [Fact]
    public async Task SkipAndExclude_BecomeNameSets_AndTheExcludedServiceIsNotAnApp()
    {
        var (builder, caravana) = await AppHost();
        builder.AddContainer("postgres", "postgres").WithCaravanaSkipRedeploy(caravana);
        builder.AddContainer("keycloak", "keycloak").WithCaravanaExclude(caravana);
        var log = new ListLogger();

        var plan = await Plan(builder, caravana, log);

        Assert.Equal(["postgres"], plan.Skip);
        Assert.Equal(["keycloak"], plan.Exclude);
        Assert.Equal(["postgres", "api"], plan.Apps.Select(a => a.Name));
        // A reference to the excluded resource is expected: its app may well exist.
        Assert.DoesNotContain("excluded", log.All);
    }

    [Fact]
    public async Task TheProviderSecret_NeverReachesAnApp()
    {
        var (builder, caravana) = await AppHost();

        var plan = await Plan(builder, caravana);

        var api = plan.Apps.Single(a => a.Name == "api");
        var json = JsonSerializer.Serialize(api.Overlay, CaravanaJson.Options);
        Assert.Contains("${db_password}", json);
        foreach (var text in plan.Apps.Select(a => a.ComposeYaml + JsonSerializer.Serialize(a.Overlay, CaravanaJson.Options)))
        {
            Assert.DoesNotContain(RealValue, text);
            Assert.DoesNotContain("caravana-ref-", text);
        }
    }

    [Fact]
    public async Task AResourceNameCaravanaDoesNotTake_IsRefusedNamingIt_BeforeAnythingIsSent()
    {
        var (builder, caravana) = await AppHost();
        const string compose = "services:\n  Web_App:\n    image: \"x\"\n";

        var ex = await Assert.ThrowsAsync<CaravanaDeployException>(() =>
            CaravanaDeployer.BuildPerResourcePlanAsync(caravana.Resource, builder.Resources, compose, Env(), new ListLogger(), new SecretRedactor(), Ct)
        );

        Assert.Contains("'Web_App'", ex.Message);
        Assert.Contains("Rename the resource", ex.Message);
    }

    [Fact]
    public async Task ALongAppId_IsRefused_NamingTheResourceAndTheLimit()
    {
        var (builder, caravana) = await AppHost();
        var name = new string('a', 23); // shop: "banana--production--" + 23 + 1 + 23 = 66
        var compose = $"services:\n  {name}:\n    image: \"x\"\n  ok:\n    image: \"y\"\n";

        var ex = await Assert.ThrowsAsync<CaravanaDeployException>(() =>
            CaravanaDeployer.BuildPerResourcePlanAsync(caravana.Resource, builder.Resources, compose, Env(), new ListLogger(), new SecretRedactor(), Ct)
        );

        Assert.Contains($"'{name}'", ex.Message);
        Assert.Contains("63", ex.Message);
        Assert.DoesNotContain("'ok'", ex.Message);
    }

    [Theory]
    [InlineData("default", "production", 31, true)] // the app ID is the bare name: 31 + 1 + 31 = 63
    [InlineData("default", "production", 32, false)]
    [InlineData("shop", "production", 22, true)] // "shop--production--" is 18: 18 + 22 + 1 + 22 = 63
    [InlineData("shop", "production", 23, false)]
    public void TheLimit_IsTheAppIdPlusADashPlusTheServiceName(string project, string environment, int length, bool fits)
    {
        var problems = CaravanaDeployer.ValidateApps(project, environment, [new string('a', length)]);

        Assert.Equal(fits, problems.Count == 0);
        if (!fits)
            Assert.Contains("63", problems[0]);
    }

    [Fact]
    public void ValidateApps_ReportsEveryProblem_NotJustTheFirst()
    {
        var problems = CaravanaDeployer.ValidateApps("shop", "production", ["Bad_Name", "fine", new string('b', 40)]);

        Assert.Equal(2, problems.Count);
        Assert.Contains("'Bad_Name'", problems[0]);
        Assert.Contains(new string('b', 40), problems[1]);
    }

    [Fact]
    public async Task TheComposeLayout_IsUnchanged_WhenTheTransformRunsForIt()
    {
        var builder = DistributedApplication.CreateBuilder(["--operation", "publish"]);
        builder.Configuration["Parameters:db-password"] = RealValue;
        builder.AddParameter("db-password", secret: true).AsCaravanaProviderSecret("bella-prod", "DB_PASSWORD");
        var caravana = builder.PublishToCaravana("banana");
        builder.AddContainer("keycloak", "keycloak").WithCaravanaExclude(caravana);
        var log = new ListLogger();

        var request = await CaravanaDeployer.BuildRequestAsync(caravana.Resource, builder.Resources, BananaCompose(), Env(), log, new SecretRedactor(), Ct);

        // One file without the excluded service, and the warning the Compose layout has always given about
        // a reference to it.
        Assert.DoesNotContain("  keycloak:", request.Compose);
        Assert.Contains("excluded service 'keycloak'", log.All);
    }

    [Fact]
    public async Task ComposeLayoutAppId_IsNullForAnAppHostNameThatCantBeAnAppName()
    {
        var (_, caravana) = await AppHost("Banana", s => s.Project = "banana");

        // The project is fine, but the Compose layout would have named its app "Banana".
        Assert.Null(CaravanaDeployer.ComposeLayoutAppId(caravana.Resource));
    }

    [Fact]
    public void TheCompletionText_CountsEachOutcome()
    {
        var result = new PerResourceResult(
            [
                new AppOutcome("a", AppOutcomeKind.Deployed),
                new AppOutcome("b", AppOutcomeKind.Deployed),
                new AppOutcome("c", AppOutcomeKind.Skipped),
                new AppOutcome("d", AppOutcomeKind.Excluded),
                new AppOutcome("e", AppOutcomeKind.Unchanged),
            ],
            false
        );

        Assert.Equal("5 apps: 2 deployed, 1 unchanged, 1 skipped, 1 excluded", CaravanaDeployer.CompletionText(result));
    }
}
