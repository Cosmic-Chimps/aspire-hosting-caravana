using Xunit;

namespace CosmicChimps.Aspire.Hosting.Caravana.Tests;

/// <summary>What the transform does differently when each resource is its own app.</summary>
public class AppPerResourceTransformTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    private static TransformResult Run(bool appPerResource, string excluded)
    {
        var secrets = new Dictionary<string, string> { ["CACHE_PASSWORD"] = "s3cret-test" };
        return CaravanaComposeTransformer.Transform(
            new TransformInput(
                Fixture("docker-compose.yaml"),
                EnvFile.Parse(Fixture("env.Production.fixture")),
                secrets,
                DeployDashboard: false,
                new Dictionary<string, CaravanaServiceSettings> { [excluded] = new() { Exclude = true } },
                AppPerResource: appPerResource
            )
        );
    }

    [Fact]
    public void WithTheComposeLayout_AReferenceToAnExcludedService_StillWarns()
    {
        var result = Run(appPerResource: false, excluded: "cache");

        Assert.Contains(result.Warnings, w => w.Contains("'webfrontend'") && w.Contains("'cache'"));
    }

    [Fact]
    public void WithAppPerResource_AReferenceToAnExcludedService_DoesNotWarn()
    {
        var result = Run(appPerResource: true, excluded: "cache");

        Assert.True(result.Success, string.Join("; ", result.Errors));
        Assert.DoesNotContain(result.Warnings, w => w.Contains("excluded"));
    }

    [Fact]
    public void WithAppPerResource_TheExcludedServiceIsStillDropped_WithItsDependsOn()
    {
        var result = Run(appPerResource: true, excluded: "cache");

        Assert.DoesNotContain("redis:8.6", result.Compose);
        Assert.DoesNotContain("cache:\n    condition", result.Compose);
    }

    [Fact]
    public void TheFlagDefaultsToFalse()
    {
        var input = new TransformInput("", new Dictionary<string, string>(), new Dictionary<string, string>(), false, new Dictionary<string, CaravanaServiceSettings>());

        Assert.False(input.AppPerResource);
    }
}
