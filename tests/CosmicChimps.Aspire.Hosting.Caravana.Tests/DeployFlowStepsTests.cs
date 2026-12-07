using System.Net;
using CosmicChimps.Aspire.Hosting.Caravana.Models;
using Xunit;

namespace CosmicChimps.Aspire.Hosting.Caravana.Tests;

/// <summary>The steps <see cref="CaravanaDeployFlow"/> exposes for the per-resource flow: version check, place, deploy.</summary>
public class DeployFlowStepsTests
{
    private const string Token = "cvat_token-test-0001";
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private static (CaravanaDeployFlow Flow, ListLogger Log) NewFlow(FakeHandler handler)
    {
        var redactor = new SecretRedactor();
        redactor.Add(Token);
        var log = new ListLogger();
        return (new CaravanaDeployFlow(new CaravanaApiClient(handler.Client(), Token, redactor), redactor, log), log);
    }

    private static FakeHandler Health(string? version) =>
        new(r =>
            r.Path == "/v1/health"
                ? FakeHandler.Json(HttpStatusCode.OK, version is null ? "{}" : $$"""{"version":"{{version}}"}""")
                : FakeHandler.Error(HttpStatusCode.NotFound, "not_found", $"unexpected {r}")
        );

    private static ComposeRequest Plain() => new("services:\n  web:\n    image: \"x\"\n", null, new Dictionary<string, ComposeOverlay>());

    private static ComposeRequest WithTemplate() =>
        new(
            "services:\n  web:\n    image: \"x\"\n",
            null,
            new Dictionary<string, ComposeOverlay>
            {
                ["web"] = new()
                {
                    Secrets =
                    [
                        OverlaySecret.FromTemplate("DB", "Host=db;Password=${pw}", new Dictionary<string, SecretReference> { ["pw"] = new("bella", "db/pw") }),
                    ],
                },
            }
        );

    private static Task Check(CaravanaDeployFlow flow, ComposeRequest[] bodies, bool layout = false) =>
        flow.CheckServerAsync(
            layout ? CaravanaVersions.MinForAppPerResource : null,
            layout ? "one Caravana app per resource" : null,
            layout ? "Resources would not reach each other by name." : null,
            bodies,
            Ct
        );

    [Fact]
    public async Task WithNothingThatNeedsAVersion_NothingIsRead()
    {
        var handler = Health("0.1.0");
        var (flow, _) = NewFlow(handler);

        await Check(flow, [Plain(), Plain()]);

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task TheLayout_NeedsCaravana0252()
    {
        var (flow, _) = NewFlow(Health("0.25.1"));

        var ex = await Assert.ThrowsAsync<CaravanaDeployException>(() => Check(flow, [Plain()], layout: true));

        Assert.Contains("0.25.2", ex.Message);
        Assert.Contains("one Caravana app per resource", ex.Message);
        Assert.Contains("0.25.1", ex.Message);
        Assert.Contains("Resources would not reach each other by name.", ex.Message);
        Assert.Contains("Nothing was sent", ex.Message);
    }

    [Theory]
    [InlineData("0.25.2")]
    [InlineData("0.26.0")]
    [InlineData("v1.0.0")]
    [InlineData("0.25.2-rc.1")]
    public async Task TheLayout_IsAccepted_From0252(string version)
    {
        var handler = Health(version);
        var (flow, _) = NewFlow(handler);

        await Check(flow, [Plain()], layout: true);

        Assert.Single(handler.Requests);
    }

    [Fact]
    public async Task TheStrictestNeedWins_AndNamesItsOwnReason()
    {
        // 0.24.0 has secret templates (0.23.0) but not the layout (0.25.2).
        var (flow, _) = NewFlow(Health("0.24.0"));
        var layoutFirst = await Assert.ThrowsAsync<CaravanaDeployException>(() => Check(flow, [WithTemplate()], layout: true));
        Assert.Contains("one Caravana app per resource", layoutFirst.Message);

        // Without the layout, the same Caravana is enough for the templates.
        await Check(flow, [WithTemplate()]);

        // Too old for the templates: the secret's reason is the one given.
        var (old, _) = NewFlow(Health("0.22.0"));
        var templates = await Assert.ThrowsAsync<CaravanaDeployException>(() => Check(old, [Plain(), WithTemplate()]));
        Assert.Contains("secret templates", templates.Message);
        Assert.Contains("leave the secret without a value", templates.Message);
    }

    [Fact]
    public async Task ADevBuild_IsAllowed_WithAWarning()
    {
        var (flow, log) = NewFlow(Health("dev"));

        await Check(flow, [Plain()], layout: true);

        Assert.Contains("Warning:", log.All);
        Assert.Contains("one Caravana app per resource", log.All);
    }

    [Fact]
    public async Task AVersionThatCantBeRead_RefusesBeforeAnythingIsSent()
    {
        var handler = new FakeHandler(_ => FakeHandler.Error(HttpStatusCode.ServiceUnavailable, "down", $"down {Token}"));
        var (flow, _) = NewFlow(handler);

        var ex = await Assert.ThrowsAsync<CaravanaDeployException>(() => Check(flow, [Plain()], layout: true));

        Assert.Contains("Nothing was sent", ex.Message);
        Assert.DoesNotContain(Token, ex.Message);
    }

    [Fact]
    public async Task EnsurePlace_ForTheDefaultPlace_ReadsNothing()
    {
        var handler = Health("0.25.2");
        var (flow, _) = NewFlow(handler);

        Assert.True(await flow.EnsurePlaceAsync("default", "production", Ct));

        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task EnsurePlace_CreatesAMissingProjectAndEnvironment()
    {
        var handler = new FakeHandler(r =>
            (r.Method.Method, r.Path) switch
            {
                ("GET", "/v1/projects/shop") => FakeHandler.Error(HttpStatusCode.NotFound, "not_found", "no"),
                ("POST", "/v1/projects") => FakeHandler.Json(HttpStatusCode.Created, "{}"),
                ("POST", "/v1/projects/shop/environments") => FakeHandler.Json(HttpStatusCode.Created, "{}"),
                _ => FakeHandler.Error(HttpStatusCode.NotFound, "not_found", $"unexpected {r}"),
            }
        );
        var (flow, _) = NewFlow(handler);

        Assert.True(await flow.EnsurePlaceAsync("shop", "staging", Ct));

        Assert.Equal(
            ["GET /v1/projects/shop", "POST /v1/projects", "POST /v1/projects/shop/environments"],
            handler.Requests.Select(r => r.ToString())
        );
    }

    [Fact]
    public async Task EnsurePlace_WithATokenThatCantReadProjects_AssumesThePlaceExists()
    {
        var handler = new FakeHandler(_ => FakeHandler.Error(HttpStatusCode.Forbidden, "forbidden", "no"));
        var (flow, _) = NewFlow(handler);

        Assert.False(await flow.EnsurePlaceAsync("shop", "production", Ct));
    }

    [Fact]
    public async Task DeployAndWait_DeploysTheAppOfThePlan_AndWaitsForIt()
    {
        var handler = new FakeHandler(r =>
            (r.Method.Method, r.Path) switch
            {
                ("GET", "/v1/apps/shop--production--db") => FakeHandler.Error(HttpStatusCode.NotFound, "not_found", "no"),
                ("POST", "/v1/apps/shop--production--db/compose") => FakeHandler.Json(
                    HttpStatusCode.Accepted,
                    FakeHandler.Deployment("pending"),
                    "/v1/apps/shop--production--db/deployments/d1"
                ),
                ("GET", "/v1/apps/shop--production--db/deployments/d1") => FakeHandler.Json(HttpStatusCode.OK, FakeHandler.Deployment("healthy")),
                _ => FakeHandler.Error(HttpStatusCode.NotFound, "not_found", $"unexpected {r}"),
            }
        );
        var (flow, _) = NewFlow(handler);
        var plan = new DeployPlan(
            "shop",
            "production",
            "db",
            Plain(),
            Wait: true,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(1),
            new Dictionary<string, string>()
        );

        var deployment = await flow.DeployAndWaitAsync(plan, placeIsGuaranteed: true, Ct);

        Assert.Equal("healthy", deployment.Status);
        Assert.Contains(handler.Requests, r => r.Method == HttpMethod.Post && r.Path == "/v1/apps/shop--production--db/compose");
    }
}
