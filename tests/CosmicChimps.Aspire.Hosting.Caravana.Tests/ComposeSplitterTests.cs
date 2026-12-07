using CosmicChimps.Aspire.Hosting.Caravana.Models;
using Xunit;
using YamlDotNet.RepresentationModel;

namespace CosmicChimps.Aspire.Hosting.Caravana.Tests;

/// <summary>The split of the transformed Compose file into one single-service file per resource.</summary>
public class ComposeSplitterTests
{
    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name));

    /// <summary>The example AppHost's Compose output, transformed as the publisher does.</summary>
    private static TransformResult TransformExample()
    {
        var web = new CaravanaServiceSettings { HasHealth = true, HealthPath = "/health" };
        web.Domains.Add(("shop.example.com", null));
        var files = new CaravanaServiceSettings { BackupEngine = CaravanaBackupEngine.Volume };
        return CaravanaComposeTransformer.Transform(
            new TransformInput(
                Fixture("example-docker-compose.yaml"),
                new Dictionary<string, string>
                {
                    ["WEB_IMAGE"] = "ghcr.io/acme/web:20261019",
                    ["WEB_PORT"] = "8080",
                    ["REDIS_PASSWORD"] = "s3cret-test",
                },
                new Dictionary<string, string> { ["REDIS_PASSWORD"] = "s3cret-test" },
                DeployDashboard: false,
                new Dictionary<string, CaravanaServiceSettings> { ["web"] = web, ["files"] = files },
                AppPerResource: true
            )
        );
    }

    /// <summary>The other fixture: a Seq with a volume, an API and a web front that wait for each other.</summary>
    private static TransformResult TransformDemo() =>
        CaravanaComposeTransformer.Transform(
            new TransformInput(
                Fixture("docker-compose.yaml"),
                EnvFile.Parse(Fixture("env.Production.fixture")),
                new Dictionary<string, string> { ["CACHE_PASSWORD"] = "s3cret-test" },
                DeployDashboard: false,
                new Dictionary<string, CaravanaServiceSettings>(),
                AppPerResource: true
            )
        );

    private static YamlMappingNode Parse(string yaml)
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(yaml));
        return (YamlMappingNode)stream.Documents[0].RootNode;
    }

    private static YamlNode? Child(YamlMappingNode node, string key) =>
        node.Children.TryGetValue(new YamlScalarNode(key), out var value) ? value : null;

    private static IReadOnlyList<string> Keys(YamlNode? node) =>
        node is YamlMappingNode map ? map.Children.Keys.Select(k => ((YamlScalarNode)k).Value!).ToList() : [];

    private static IReadOnlyList<ResourceApp> Split(TransformResult result)
    {
        Assert.True(result.Success, string.Join("; ", result.Errors));
        return CaravanaComposeSplitter.Split(result.Compose!, result.Services);
    }

    [Fact]
    public void EachServiceBecomesOnePiece_InFileOrder_WithExactlyOneService()
    {
        var transformed = TransformExample();
        var apps = Split(transformed);

        Assert.Equal(["cache", "files", "web"], apps.Select(a => a.Name));
        foreach (var app in apps)
            Assert.Equal([app.Name], Keys(Child(Parse(app.ComposeYaml), "services")));
    }

    [Fact]
    public void DependsOn_IsRemovedFromTheFile_AndRecorded()
    {
        var apps = Split(TransformExample());

        var web = apps.Single(a => a.Name == "web");
        Assert.Equal(["cache"], web.DependsOn);
        Assert.DoesNotContain("depends_on", web.ComposeYaml);
        Assert.Empty(apps.Single(a => a.Name == "cache").DependsOn);
    }

    [Fact]
    public void DependsOn_InTheListForm_IsRemovedAndRecordedToo()
    {
        const string compose = """
            services:
              db:
                image: "postgres"
              web:
                image: "web"
                depends_on:
                  - "db"
                  - "cache"
            """;

        var apps = CaravanaComposeSplitter.Split(compose, new Dictionary<string, ComposeOverlay>());

        var web = apps.Single(a => a.Name == "web");
        Assert.Equal(["db", "cache"], web.DependsOn);
        Assert.DoesNotContain("depends_on", web.ComposeYaml);
    }

    [Fact]
    public void AVolume_GoesOnlyWithTheServiceThatMountsIt()
    {
        var apps = Split(TransformExample());

        var files = Parse(apps.Single(a => a.Name == "files").ComposeYaml);
        Assert.Equal(["files-data"], Keys(Child(files, "volumes")));
        foreach (var other in apps.Where(a => a.Name != "files"))
            Assert.Null(Child(Parse(other.ComposeYaml), "volumes"));
    }

    [Fact]
    public void TheDemoFixture_KeepsTheRenamedVolumeWithItsService()
    {
        var apps = Split(TransformDemo());

        var seq = Parse(apps.Single(a => a.Name == "seq").ComposeYaml);
        Assert.Equal(["seq-data"], Keys(Child(seq, "volumes")));
        Assert.Contains("source: \"seq-data\"", apps.Single(a => a.Name == "seq").ComposeYaml);
        Assert.Equal(["cache", "apiservice"], apps.Single(a => a.Name == "webfrontend").DependsOn);
    }

    [Fact]
    public void ANetwork_IsKeptOnlyForTheServicesThatNameIt()
    {
        const string compose = """
            services:
              a:
                image: "a"
                networks:
                  - "front"
              b:
                image: "b"
                networks:
                  back:
                    aliases:
                      - "bee"
              c:
                image: "c"
            networks:
              front:
                driver: "bridge"
              back:
                driver: "bridge"
            """;

        var apps = CaravanaComposeSplitter.Split(compose, new Dictionary<string, ComposeOverlay>());

        Assert.Equal(["front"], Keys(Child(Parse(apps[0].ComposeYaml), "networks")));
        Assert.Equal(["back"], Keys(Child(Parse(apps[1].ComposeYaml), "networks")));
        Assert.Null(Child(Parse(apps[2].ComposeYaml), "networks"));
    }

    [Fact]
    public void OtherTopLevelKeys_AreCopiedAsTheyAre()
    {
        const string compose = """
            name: "shop"
            x-common:
              restart: "always"
            services:
              a:
                image: "a"
              b:
                image: "b"
            """;

        var apps = CaravanaComposeSplitter.Split(compose, new Dictionary<string, ComposeOverlay>());

        foreach (var app in apps)
        {
            var root = Parse(app.ComposeYaml);
            Assert.Equal("shop", ((YamlScalarNode)Child(root, "name")!).Value);
            Assert.Equal(["restart"], Keys(Child(root, "x-common")));
        }
    }

    [Fact]
    public void TheOverlay_IsMatchedByName_AndIsNullWhenTheServiceHasNone()
    {
        var transformed = TransformExample();
        var apps = Split(transformed);

        Assert.Same(transformed.Services["web"], apps.Single(a => a.Name == "web").Overlay);
        Assert.Equal("shop.example.com", apps.Single(a => a.Name == "web").Overlay!.Domains![0].Host);
        Assert.Equal("volume", apps.Single(a => a.Name == "files").Overlay!.Backup!.Engine);
        Assert.Equal(["REDIS_PASSWORD"], apps.Single(a => a.Name == "cache").Overlay!.Secrets!.Select(s => s.Name));

        var bare = CaravanaComposeSplitter.Split("services:\n  a:\n    image: \"a\"\n", new Dictionary<string, ComposeOverlay>());
        Assert.Null(bare.Single().Overlay);
    }

    [Fact]
    public void TheOutput_IsDeterministic()
    {
        var transformed = TransformExample();

        var first = CaravanaComposeSplitter.Split(transformed.Compose!, transformed.Services);
        var second = CaravanaComposeSplitter.Split(transformed.Compose!, transformed.Services);

        Assert.Equal(first.Select(a => a.ComposeYaml), second.Select(a => a.ComposeYaml));
        Assert.All(first, a => Assert.EndsWith("\n", a.ComposeYaml));
        Assert.All(first, a => Assert.DoesNotContain("---", a.ComposeYaml));
    }

    [Fact]
    public void ASecretValue_NeverReachesAPiece()
    {
        var apps = Split(TransformExample());

        Assert.All(apps, a => Assert.DoesNotContain("s3cret-test", a.ComposeYaml));
    }

    [Fact]
    public void ThePieceOfAService_IsTheServicesOwnTextOfTheTransformedFile()
    {
        var transformed = TransformExample();
        var apps = Split(transformed);

        var cache = Parse(apps.Single(a => a.Name == "cache").ComposeYaml);
        var service = (YamlMappingNode)Child((YamlMappingNode)Child(cache, "services")!, "cache")!;
        Assert.Equal("docker.io/library/redis:8.6", ((YamlScalarNode)Child(service, "image")!).Value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("- a\n- b\n")]
    [InlineData("name: x\n")]
    [InlineData("services: [\n")]
    public void AFileWithoutServices_IsRefused(string compose)
    {
        Assert.Throws<CaravanaDeployException>(() =>
            CaravanaComposeSplitter.Split(compose, new Dictionary<string, ComposeOverlay>())
        );
    }
}
