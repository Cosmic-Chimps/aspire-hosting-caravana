using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Dotnet;
using Xunit;

namespace CosmicChimps.Aspire.Hosting.Caravana.Tests;

/// <summary>
/// Aspire 17 adds a .NET project by path (<c>AddDotnetProject</c>, a <see cref="DotnetProjectResource"/>)
/// instead of by generated type (<c>AddProject&lt;T&gt;</c>, a <c>ProjectResource</c>). The library never
/// looks at the resource type, so it must treat the new kind like any other compute resource.
/// </summary>
public class DotnetProjectTests
{
    private static string FixtureProject =>
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "DotnetProject", "FixtureWeb.csproj");

    [Fact]
    public async Task ADotnetProject_BecomesAComposeServiceWithAnImagePlaceholder_ThroughThePublishPath()
    {
        var output = Path.Combine(Path.GetTempPath(), "caravana-dotnet-" + Guid.NewGuid().ToString("N"));
        try
        {
            var builder = DistributedApplication.CreateBuilder(["--operation", "publish", "--output-path", output]);
            var caravana = builder.PublishToCaravana("shop", s =>
            {
                s.Url = "https://caravana.example.com";
                s.Token = "token-value";
            });
            var web = builder
                .AddDotnetProject("web", FixtureProject)
                .WithHttpEndpoint(targetPort: 8080)
                .WithCaravanaHealthCheck(caravana, "/health")
                .WithCaravanaDomain(caravana, "shop.example.com");

            Assert.IsType<DotnetProjectResource>(web.Resource);

            using var app = builder.Build();
            await app.RunAsync(TestContext.Current.CancellationToken);

            var compose = await File.ReadAllTextAsync(Path.Combine(output, "docker-compose.yaml"), TestContext.Current.CancellationToken);

            // The compose publisher saw the resource and gave it a service built from a pushed image.
            Assert.Contains("\n  web:", compose);
            Assert.Contains("${WEB_IMAGE}", compose);

            // And the library's own annotations on the resource are what the deployer reads.
            Assert.Contains(caravana.Resource.Annotations.OfType<CaravanaHealthAnnotation>(), a => a.ServiceName == "web");
            Assert.Contains(caravana.Resource.Annotations.OfType<CaravanaDomainAnnotation>(), a => a.ServiceName == "web");
        }
        finally
        {
            if (Directory.Exists(output))
                Directory.Delete(output, recursive: true);
        }
    }
}
