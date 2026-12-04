using System.Net;
using Xunit;

namespace CosmicChimps.Aspire.Hosting.Caravana.Tests;

/// <summary>What the client reads from an app and from the list of apps, with the optional parts present and absent.</summary>
public class ApiClientAppTests
{
    private const string Token = "cvat_token-test-0001";
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private static (CaravanaApiClient Api, FakeHandler Handler) Client(Func<SeenRequest, HttpResponseMessage> respond)
    {
        var handler = new FakeHandler(respond);
        var redactor = new SecretRedactor();
        redactor.Add(Token);
        return (new CaravanaApiClient(handler.Client(), Token, redactor), handler);
    }

    [Fact]
    public async Task AnApp_WithOnlyARevision_HasNoServicesAndNoConflicts()
    {
        var (api, _) = Client(_ => FakeHandler.Json(HttpStatusCode.OK, """{"revision":"abc"}"""));

        var app = await api.GetAppAsync("shop", Ct);

        Assert.Equal("abc", app!.Revision);
        Assert.Empty(app.Services);
        Assert.Empty(app.Conflicts);
    }

    [Fact]
    public async Task AnApp_ListsItsServiceNames()
    {
        var (api, _) = Client(_ =>
            FakeHandler.Json(
                HttpStatusCode.OK,
                """{"revision":"abc","app":{"services":[{"name":"web","image":"x"},{"name":"db"}]}}"""
            )
        );

        var app = await api.GetAppAsync("shop", Ct);

        Assert.Equal(["web", "db"], app!.Services);
    }

    [Fact]
    public async Task AnApp_ListsTheNamesItSharesWithAnotherApp_FlattenedWithItsService()
    {
        var (api, _) = Client(_ =>
            FakeHandler.Json(
                HttpStatusCode.OK,
                """
                {"revision":"abc","addresses":[
                  {"service":"web","ports":[8080],"names":["web"],"ownName":"web"},
                  {"service":"web","ports":[8080],"names":["web"],"conflicts":[{"name":"web","app":"other","service":"frontend"}]},
                  {"service":"db","ports":[],"names":["db"],"conflicts":[{"name":"db","app":"legacy","service":"db"},{"name":"pg","app":"legacy","service":"db"}]}
                ]}
                """
            )
        );

        var app = await api.GetAppAsync("shop--production--web", Ct);

        Assert.Equal(
            [
                new NameConflict("web", "web", "other", "frontend"),
                new NameConflict("db", "db", "legacy", "db"),
                new NameConflict("db", "pg", "legacy", "db"),
            ],
            app!.Conflicts
        );
    }

    [Fact]
    public async Task AnAppAnswerWithOddShapes_IsReadWithoutFailing()
    {
        var (api, _) = Client(_ =>
            FakeHandler.Json(
                HttpStatusCode.OK,
                """{"revision":"abc","app":{"services":"none"},"addresses":[1,{"service":"web","conflicts":"x"},{"conflicts":[]}]}"""
            )
        );

        var app = await api.GetAppAsync("shop", Ct);

        Assert.Empty(app!.Services);
        Assert.Empty(app.Conflicts);
    }

    [Fact]
    public async Task ListApps_AsksForTheProjectAndEnvironment_AndReturnsTheAppNames()
    {
        var (api, handler) = Client(_ =>
            FakeHandler.Json(
                HttpStatusCode.OK,
                """{"apps":[{"appName":"web","project":"shop","environment":"production","status":"healthy"},{"appName":"db","project":"shop","environment":"production"}]}"""
            )
        );

        var names = await api.ListAppsAsync("shop", "production", Ct);

        Assert.Equal(["web", "db"], names);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Get, request.Method);
        Assert.Equal("/v1/apps?project=shop&environment=production", request.Path);
        Assert.Equal($"Bearer {Token}", request.Header("Authorization"));
    }

    [Fact]
    public async Task ListApps_WithNoApps_IsEmpty()
    {
        var (api, _) = Client(_ => FakeHandler.Json(HttpStatusCode.OK, """{"apps":[]}"""));

        Assert.Empty(await api.ListAppsAsync("shop", "production", Ct));
    }

    [Fact]
    public async Task ListApps_WithoutTheAppsProperty_IsEmpty()
    {
        var (api, _) = Client(_ => FakeHandler.Json(HttpStatusCode.OK, "{}"));

        Assert.Empty(await api.ListAppsAsync("shop", "production", Ct));
    }

    [Fact]
    public async Task ListApps_EscapesTheNames()
    {
        var (api, handler) = Client(_ => FakeHandler.Json(HttpStatusCode.OK, """{"apps":[]}"""));

        await api.ListAppsAsync("a&b", "c d", Ct);

        Assert.Equal("/v1/apps?project=a%26b&environment=c%20d", Assert.Single(handler.Requests).Path);
    }

    [Fact]
    public async Task ListApps_AnError_IsAnApiException_WithoutTheToken()
    {
        var (api, _) = Client(_ => FakeHandler.Error(HttpStatusCode.Forbidden, "forbidden", $"nope {Token}"));

        var ex = await Assert.ThrowsAsync<CaravanaApiException>(() => api.ListAppsAsync("shop", "production", Ct));

        Assert.Equal(403, ex.Status);
        Assert.DoesNotContain(Token, ex.Describe());
    }
}
