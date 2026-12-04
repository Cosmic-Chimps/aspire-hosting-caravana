using Xunit;

namespace CosmicChimps.Aspire.Hosting.Caravana.Tests;

/// <summary>The order the per-resource apps are deployed in: layers of the <c>depends_on</c> graph.</summary>
public class DeployWavesTests
{
    private static ResourceApp App(string name, params string[] dependsOn) => new(name, "", null, dependsOn);

    private static string[][] Names(IReadOnlyList<IReadOnlyList<ResourceApp>> waves) =>
        waves.Select(w => w.Select(a => a.Name).ToArray()).ToArray();

    [Fact]
    public void AppsThatDontWaitForEachOther_ShareOneWave_InTheirOrder()
    {
        var waves = CaravanaComposeSplitter.Waves([App("web"), App("cache"), App("db")]);

        Assert.Equal([["web", "cache", "db"]], Names(waves));
    }

    [Fact]
    public void AChain_MakesOrderedWaves()
    {
        var waves = CaravanaComposeSplitter.Waves([App("web", "api"), App("api", "db"), App("db")]);

        Assert.Equal([["db"], ["api"], ["web"]], Names(waves));
    }

    [Fact]
    public void ADiamond_PutsTheSharedDependencyFirst_AndTheJoinLast()
    {
        var waves = CaravanaComposeSplitter.Waves(
            [App("web", "api", "cache"), App("api", "db"), App("cache", "db"), App("db")]
        );

        Assert.Equal([["db"], ["api", "cache"], ["web"]], Names(waves));
    }

    [Fact]
    public void AnAppWaitsOnlyForTheWaveItsSlowestDependencyIsIn()
    {
        var waves = CaravanaComposeSplitter.Waves([App("web", "db"), App("db"), App("worker", "web"), App("cache")]);

        Assert.Equal([["db", "cache"], ["web"], ["worker"]], Names(waves));
    }

    [Fact]
    public void ADependencyThatIsNotInTheList_IsIgnored()
    {
        var waves = CaravanaComposeSplitter.Waves([App("web", "dashboard", "cache"), App("cache")]);

        Assert.Equal([["cache"], ["web"]], Names(waves));
    }

    [Fact]
    public void ADependencyOnlyOnAnAbsentApp_PutsTheAppInTheFirstWave()
    {
        var waves = CaravanaComposeSplitter.Waves([App("web", "postgres")]);

        Assert.Equal([["web"]], Names(waves));
    }

    [Fact]
    public void ACycle_Throws_NamingTheServices()
    {
        var ex = Assert.Throws<CaravanaDeployException>(() =>
            CaravanaComposeSplitter.Waves([App("a", "b"), App("b", "a"), App("free")])
        );

        Assert.Contains("'a'", ex.Message);
        Assert.Contains("'b'", ex.Message);
        Assert.DoesNotContain("'free'", ex.Message);
    }

    [Fact]
    public void AnAppThatWaitsForItself_IsACycle()
    {
        var ex = Assert.Throws<CaravanaDeployException>(() => CaravanaComposeSplitter.Waves([App("a", "a")]));

        Assert.Contains("'a'", ex.Message);
    }

    [Fact]
    public void NoApps_MakeNoWaves()
    {
        Assert.Empty(CaravanaComposeSplitter.Waves([]));
    }
}
