using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Xunit;

namespace CosmicChimps.Aspire.Hosting.Caravana.Tests;

/// <summary>The layout setting: how the project defaults, and what the layouts allow.</summary>
public class LayoutSettingsTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private static IResourceBuilder<CaravanaResource> Publish(
        string name,
        Action<CaravanaSettings>? configure = null
    )
    {
        var builder = DistributedApplication.CreateBuilder(["--operation", "publish"]);
        return builder.PublishToCaravana(
            name,
            s =>
            {
                s.Url = "https://c.example.com";
                s.Token = "cvat_test-token";
                configure?.Invoke(s);
            }
        );
    }

    [Fact]
    public void TheLayout_DefaultsToCompose()
    {
        Assert.Equal(CaravanaLayout.Compose, new CaravanaSettings().Layout);
        Assert.Equal(CaravanaLayout.Compose, Publish("shop").Resource.Layout);
    }

    [Fact]
    public void TheLayout_IsCopiedOntoTheResource()
    {
        var caravana = Publish("shop", s => s.Layout = CaravanaLayout.AppPerResource);

        Assert.Equal(CaravanaLayout.AppPerResource, caravana.Resource.Layout);
    }

    [Fact]
    public async Task WithAppPerResource_TheProjectDefaultsToTheAppHostName()
    {
        var caravana = Publish("shop", s => s.Layout = CaravanaLayout.AppPerResource);

        await caravana.Resource.ResolveConfigurationAsync(Ct);

        Assert.Equal("shop", caravana.Resource.Project);
        // The Compose layout's place is kept for the check on a Compose app left behind.
        Assert.Equal("default", caravana.Resource.ComposeLayoutProject);
    }

    [Fact]
    public async Task WithCompose_TheProjectStillDefaultsToDefault()
    {
        var caravana = Publish("shop");

        await caravana.Resource.ResolveConfigurationAsync(Ct);

        Assert.Equal("default", caravana.Resource.Project);
        Assert.Equal("default", caravana.Resource.ComposeLayoutProject);
    }

    [Fact]
    public async Task AnExplicitProject_WinsInBothLayouts()
    {
        var perResource = Publish("shop", s =>
        {
            s.Layout = CaravanaLayout.AppPerResource;
            s.Project = "store";
        });
        var compose = Publish("shop", s => s.Project = "store");

        await perResource.Resource.ResolveConfigurationAsync(Ct);
        await compose.Resource.ResolveConfigurationAsync(Ct);

        Assert.Equal("store", perResource.Resource.Project);
        Assert.Equal("store", perResource.Resource.ComposeLayoutProject);
        Assert.Equal("store", compose.Resource.Project);
    }

    [Fact]
    public async Task WithAppPerResource_AnAppName_IsAnError()
    {
        var caravana = Publish("shop", s =>
        {
            s.Layout = CaravanaLayout.AppPerResource;
            s.AppName = "storefront";
        });
        await caravana.Resource.ResolveConfigurationAsync(Ct);

        var ex = Assert.Throws<CaravanaDeployException>(() => CaravanaDeployer.Validate(caravana.Resource, new ListLogger()));

        Assert.Contains("AppName", ex.Message);
        Assert.Contains("AppPerResource", ex.Message);
    }

    [Fact]
    public async Task WithAppPerResource_ADisplayName_IsIgnoredWithAWarning()
    {
        var caravana = Publish("shop", s =>
        {
            s.Layout = CaravanaLayout.AppPerResource;
            s.DisplayName = "The shop";
        });
        await caravana.Resource.ResolveConfigurationAsync(Ct);
        var log = new ListLogger();

        CaravanaDeployer.Validate(caravana.Resource, log);

        Assert.Contains("Warning: DisplayName is ignored", log.All);
    }

    [Fact]
    public async Task WithAppPerResource_AnAppHostNameThatIsNotACaravanaName_IsNotAnError()
    {
        // The AppHost's name is only the project's default and the Compose layout's app name here; it
        // only has to be a Caravana name when it names the project.
        var caravana = Publish("Shop", s =>
        {
            s.Layout = CaravanaLayout.AppPerResource;
            s.Project = "shop";
        });
        await caravana.Resource.ResolveConfigurationAsync(Ct);

        CaravanaDeployer.Validate(caravana.Resource, new ListLogger());
    }

    [Fact]
    public async Task WithAppPerResource_ADefaultedProjectThatIsNotACaravanaName_NamesTheProject()
    {
        var caravana = Publish("Shop", s => s.Layout = CaravanaLayout.AppPerResource);
        await caravana.Resource.ResolveConfigurationAsync(Ct);

        var ex = Assert.Throws<CaravanaDeployException>(() => CaravanaDeployer.Validate(caravana.Resource, new ListLogger()));

        Assert.Contains("Project 'Shop'", ex.Message);
    }

    [Fact]
    public async Task WithCompose_AppNameAndDisplayName_AreAsBefore()
    {
        var caravana = Publish("shop", s =>
        {
            s.AppName = "storefront";
            s.DisplayName = "The shop";
        });
        await caravana.Resource.ResolveConfigurationAsync(Ct);
        var log = new ListLogger();

        CaravanaDeployer.Validate(caravana.Resource, log);

        Assert.Equal("storefront", caravana.Resource.AppName);
        Assert.DoesNotContain("ignored", log.All);
    }

    [Fact]
    public async Task WithCaravanaSkipRedeploy_BecomesAServiceSetting_InThePerResourceLayout()
    {
        var builder = DistributedApplication.CreateBuilder(["--operation", "publish"]);
        var caravana = builder.PublishToCaravana("shop", s => s.Layout = CaravanaLayout.AppPerResource);
        builder.AddContainer("Postgres", "postgres").WithCaravanaSkipRedeploy(caravana);
        builder.AddContainer("web", "nginx");

        var settings = await CaravanaDeployer.CollectSettingsAsync(caravana.Resource, Ct);

        // The name is the Compose service name: the resource's name in lower case.
        Assert.True(settings["postgres"].SkipRedeploy);
        Assert.False(settings["postgres"].Exclude);
        Assert.DoesNotContain("web", settings.Keys);
    }

    [Fact]
    public async Task WithCaravanaSkipRedeploy_IsRefusedInTheComposeLayout_NamingTheResource()
    {
        var builder = DistributedApplication.CreateBuilder(["--operation", "publish"]);
        var caravana = builder.PublishToCaravana("shop");
        builder.AddContainer("postgres", "postgres").WithCaravanaSkipRedeploy(caravana);

        var ex = await Assert.ThrowsAsync<CaravanaDeployException>(() => CaravanaDeployer.CollectSettingsAsync(caravana.Resource, Ct));

        Assert.Contains("'postgres'", ex.Message);
        Assert.Contains("AppPerResource", ex.Message);
        Assert.Contains("Nothing was sent", ex.Message);
    }

    [Fact]
    public async Task WithCaravanaExclude_IsStillAllowedInBothLayouts()
    {
        foreach (var layout in new[] { CaravanaLayout.Compose, CaravanaLayout.AppPerResource })
        {
            var builder = DistributedApplication.CreateBuilder(["--operation", "publish"]);
            var caravana = builder.PublishToCaravana("shop", s => s.Layout = layout);
            builder.AddContainer("postgres", "postgres").WithCaravanaExclude(caravana);

            var settings = await CaravanaDeployer.CollectSettingsAsync(caravana.Resource, Ct);

            Assert.True(settings["postgres"].Exclude);
        }
    }

    [Fact]
    public void WithCaravanaSkipRedeploy_RefusesANullCaravana()
    {
        var builder = DistributedApplication.CreateBuilder(["--operation", "publish"]);

        Assert.Throws<ArgumentNullException>(() => builder.AddContainer("postgres", "postgres").WithCaravanaSkipRedeploy(null!));
    }
}
