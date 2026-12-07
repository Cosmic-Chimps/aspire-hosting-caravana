using System.Net;
using System.Text.Json;
using CosmicChimps.Aspire.Hosting.Caravana.Models;
using Xunit;

namespace CosmicChimps.Aspire.Hosting.Caravana.Tests;

/// <summary>The per-resource flow against a fake Caravana: order, skips, refusals, failures and hygiene.</summary>
public class PerResourceFlowTests
{
    private const string Token = "cvat_token-test-0001";
    private const string Secret = "s3cret-test";
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private const string Project = "shop";

    private static string Id(string name) => $"shop--production--{name}";

    /// <summary>A fake Caravana whose state a test sets up before the flow runs.</summary>
    private sealed class Lab
    {
        internal string? Version { get; set; } = "0.25.2";

        /// <summary>The apps that exist, by app ID, with the names of their services.</summary>
        internal Dictionary<string, string[]> Apps { get; } = [];

        /// <summary>What <c>GET /v1/apps?project=&amp;environment=</c> lists, by app name.</summary>
        internal List<string> Listed { get; } = [];

        /// <summary>The apps (by name) whose deployment ends <c>failed</c>.</summary>
        internal HashSet<string> Failing { get; } = [];

        /// <summary>The <c>addresses</c> JSON of an app, by app ID.</summary>
        internal Dictionary<string, string> Addresses { get; } = [];

        /// <summary>The <c>replacedServices</c> JSON array of a deployment, by app name.</summary>
        internal Dictionary<string, string> Replaced { get; } = [];

        /// <summary>The apps whose deploy is answered with an error instead of being accepted.</summary>
        internal Dictionary<string, HttpResponseMessage> RefusedDeploys { get; } = [];

        /// <summary>App IDs the token may not read (403).</summary>
        internal HashSet<string> ForbiddenApps { get; } = [];

        /// <summary>The error code of that 403: <c>token_scope</c> for a deploy token outside its scope.</summary>
        internal string ForbiddenCode { get; set; } = "token_scope";

        internal int? ListStatus { get; set; }
        internal int? ProjectStatus { get; set; }
        internal bool ProjectExists { get; set; } = true;

        internal FakeHandler Handler() => new(Answer);

        private HttpResponseMessage Answer(SeenRequest r)
        {
            var path = r.Path;
            if (r.Method == HttpMethod.Get && path == "/v1/health")
                return Version is null
                    ? FakeHandler.Error(HttpStatusCode.ServiceUnavailable, "down", "down")
                    : FakeHandler.Json(HttpStatusCode.OK, $$"""{"version":"{{Version}}"}""");

            if (r.Method == HttpMethod.Get && path == "/v1/projects/shop")
            {
                if (ProjectStatus is { } status)
                    return FakeHandler.Error((HttpStatusCode)status, "forbidden", "no");
                return ProjectExists
                    ? FakeHandler.Json(HttpStatusCode.OK, """{"name":"shop","environments":[{"name":"production"}]}""")
                    : FakeHandler.Error(HttpStatusCode.NotFound, "not_found", "no such project");
            }
            if (r.Method == HttpMethod.Post && path is "/v1/projects" or "/v1/projects/shop/environments")
                return FakeHandler.Json(HttpStatusCode.Created, "{}");

            if (r.Method == HttpMethod.Get && path.StartsWith("/v1/apps?"))
            {
                if (ListStatus is { } status)
                    return FakeHandler.Error((HttpStatusCode)status, "forbidden", $"no {Token}");
                var items = string.Join(",", Listed.Select(n => $$"""{"appName":"{{n}}","project":"shop","environment":"production"}"""));
                return FakeHandler.Json(HttpStatusCode.OK, $$"""{"apps":[{{items}}]}""");
            }

            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            // v1 / apps / {id} [/ compose | / deployments / {dep}]
            if (segments is ["v1", "apps", var id])
            {
                if (ForbiddenApps.Contains(id))
                    return FakeHandler.Error(HttpStatusCode.Forbidden, ForbiddenCode, "the token can't read this app");
                if (!Apps.TryGetValue(id, out var services))
                    return FakeHandler.Error(HttpStatusCode.NotFound, "not_found", "no such app");
                var names = string.Join(",", services.Select(s => $$"""{"name":"{{s}}"}"""));
                var addresses = Addresses.TryGetValue(id, out var a) ? $",\"addresses\":{a}" : "";
                return FakeHandler.Json(HttpStatusCode.OK, $$"""{"revision":"rev-{{id}}","app":{"services":[{{names}}]}{{addresses}}}""");
            }

            if (segments is ["v1", "apps", var appId, "compose"] && r.Method == HttpMethod.Post)
            {
                var name = appId.Split("--").Last();
                if (RefusedDeploys.TryGetValue(name, out var refused))
                    return refused;
                return FakeHandler.Json(
                    HttpStatusCode.Accepted,
                    Deployment(name, "pending"),
                    $"/v1/apps/{appId}/deployments/d-{name}"
                );
            }

            if (segments is ["v1", "apps", var appId2, "deployments", var dep] && r.Method == HttpMethod.Get)
            {
                var name = appId2.Split("--").Last();
                return FakeHandler.Json(HttpStatusCode.OK, Deployment(name, Failing.Contains(name) ? "failed" : "healthy"));
            }

            return FakeHandler.Error(HttpStatusCode.NotFound, "not_found", $"unexpected {r}");
        }

        private string Deployment(string name, string status)
        {
            var error = status == "failed" ? $",\"error\":\"boom in {name} {Secret} {Token}\"" : "";
            var replaced = Replaced.TryGetValue(name, out var json) ? $",\"replacedServices\":{json}" : "";
            return $$"""{"id":"d-{{name}}","appId":"{{Id(name)}}","status":"{{status}}"{{error}}{{replaced}},"warnings":[]}""";
        }
    }

    private static ResourceApp App(string name, bool secret = false, params string[] dependsOn) =>
        new(
            name,
            $"services:\n  {name}:\n    image: \"x-{name}\"\n",
            secret ? new ComposeOverlay { Secrets = [new OverlaySecret("DB_PASSWORD", Secret)] } : null,
            dependsOn
        );

    private static PerResourcePlan Plan(
        IReadOnlyList<ResourceApp> apps,
        string[]? skip = null,
        string[]? exclude = null,
        string? composeAppId = "shop",
        bool wait = true,
        int pollMs = 1
    ) =>
        new(
            Project,
            "production",
            composeAppId,
            apps,
            (skip ?? []).ToHashSet(),
            (exclude ?? []).ToHashSet(),
            wait,
            TimeSpan.FromSeconds(5),
            TimeSpan.FromMilliseconds(pollMs),
            new Dictionary<string, string>()
        );

    private static (CaravanaPerResourceFlow Flow, ListLogger Log) NewFlow(FakeHandler handler)
    {
        var redactor = new SecretRedactor();
        redactor.Add(Token);
        redactor.Add(Secret);
        var log = new ListLogger();
        return (new CaravanaPerResourceFlow(new CaravanaApiClient(handler.Client(), Token, redactor), redactor, log), log);
    }

    private static List<string> Posts(FakeHandler handler) =>
        handler.Requests.Where(r => r.Method == HttpMethod.Post && r.Path.EndsWith("/compose")).Select(r => r.Path.Split('/')[3].Split("--").Last()).ToList();

    private static int IndexOf(FakeHandler handler, Func<SeenRequest, bool> match) => handler.Requests.FindIndex(r => match(r));

    private static int PostIndex(FakeHandler handler, string name) =>
        IndexOf(handler, r => r.Method == HttpMethod.Post && r.Path == $"/v1/apps/{Id(name)}/compose");

    private static int PollIndex(FakeHandler handler, string name) =>
        IndexOf(handler, r => r.Method == HttpMethod.Get && r.Path == $"/v1/apps/{Id(name)}/deployments/d-{name}");

    // ── creating and ordering ────────────────────────────────────────────────

    [Fact]
    public async Task EveryApp_IsCreated_WithItsOwnFileAndOverlay_AndTheTokenOnly()
    {
        var lab = new Lab();
        var handler = lab.Handler();
        var (flow, _) = NewFlow(handler);

        var result = await flow.RunAsync(Plan([App("cache"), App("web", true, "cache")]), Ct);

        Assert.Equal(["cache", "web"], Posts(handler));
        Assert.All(result.Outcomes, o => Assert.Equal(AppOutcomeKind.Deployed, o.Kind));

        var post = handler.Requests.Single(r => r.Path == $"/v1/apps/{Id("web")}/compose");
        Assert.Equal("*", post.Header("If-None-Match"));
        Assert.Equal($"Bearer {Token}", post.Header("Authorization"));
        using var body = JsonDocument.Parse(post.Body);
        var compose = body.RootElement.GetProperty("compose").GetString()!;
        Assert.Contains("x-web", compose);
        Assert.DoesNotContain("x-cache", compose);
        Assert.False(body.RootElement.TryGetProperty("name", out _));
        // Only this service's overlay travels with it.
        Assert.Equal(["web"], body.RootElement.GetProperty("services").EnumerateObject().Select(p => p.Name));

        var cachePost = handler.Requests.Single(r => r.Path == $"/v1/apps/{Id("cache")}/compose");
        Assert.Empty(JsonDocument.Parse(cachePost.Body).RootElement.GetProperty("services").EnumerateObject());
    }

    [Fact]
    public async Task AnApp_IsSentOnlyAfterItsDependencyIsHealthy()
    {
        var lab = new Lab();
        var handler = lab.Handler();
        var (flow, _) = NewFlow(handler);

        await flow.RunAsync(Plan([App("web", false, "api"), App("api", false, "db"), App("db")]), Ct);

        Assert.Equal(["db", "api", "web"], Posts(handler));
        Assert.True(PollIndex(handler, "db") < PostIndex(handler, "api"));
        Assert.True(PollIndex(handler, "api") < PostIndex(handler, "web"));
    }

    [Fact]
    public async Task AppsThatDontDependOnEachOther_AreSentTogether()
    {
        var lab = new Lab();
        var handler = lab.Handler();
        var (flow, _) = NewFlow(handler);

        // A long poll interval, so the order doesn't depend on how fast the thread pool is.
        await flow.RunAsync(Plan([App("cache"), App("db"), App("web", false, "cache", "db")], pollMs: 200), Ct);

        // Both of the first wave are sent before either is polled.
        Assert.True(PostIndex(handler, "cache") < PollIndex(handler, "cache"));
        Assert.True(PostIndex(handler, "db") < PollIndex(handler, "cache"));
        Assert.True(PostIndex(handler, "web") > PollIndex(handler, "cache"));
        Assert.True(PostIndex(handler, "web") > PollIndex(handler, "db"));
    }

    [Fact]
    public async Task AnExistingApp_IsUpdated_WithItsRevisionAsIfMatch()
    {
        var lab = new Lab();
        lab.Apps[Id("web")] = ["web"];
        lab.Listed.Add("web");
        var handler = lab.Handler();
        var (flow, _) = NewFlow(handler);

        await flow.RunAsync(Plan([App("web")]), Ct);

        var post = Assert.Single(handler.Requests, r => r.Method == HttpMethod.Post && r.Path.EndsWith("/compose"));
        Assert.Equal($"\"rev-{Id("web")}\"", post.Header("If-Match"));
    }

    [Fact]
    public async Task ADeployThatReplacedNothing_IsReportedUnchanged_AndOneThatReplacedAService_SaysSo()
    {
        var lab = new Lab();
        lab.Apps[Id("cache")] = ["cache"];
        lab.Listed.AddRange(["cache", "web"]);
        lab.Apps[Id("web")] = ["web"];
        lab.Replaced["cache"] = "[]";
        lab.Replaced["web"] = """["web"]""";
        var (flow, _) = NewFlow(lab.Handler());

        var result = await flow.RunAsync(Plan([App("cache"), App("web")]), Ct);

        Assert.Equal(AppOutcomeKind.Unchanged, result.Outcomes.Single(o => o.Name == "cache").Kind);
        var web = result.Outcomes.Single(o => o.Name == "web");
        Assert.Equal(AppOutcomeKind.Deployed, web.Kind);
        Assert.Contains("replaced web", web.Describe());
        Assert.Contains("cache: unchanged", result.Summary);
    }

    [Fact]
    public async Task ANewApp_WhoseAnswerHasNoReplacedServices_IsDeployed()
    {
        var lab = new Lab();
        lab.Replaced["web"] = "[]"; // nothing replaced, but the app was just created
        var (flow, _) = NewFlow(lab.Handler());

        var result = await flow.RunAsync(Plan([App("web")]), Ct);

        Assert.Equal(AppOutcomeKind.Deployed, Assert.Single(result.Outcomes).Kind);
    }

    [Fact]
    public async Task AMissingProject_IsCreatedBeforeTheFirstApp()
    {
        var lab = new Lab { ProjectExists = false };
        var handler = lab.Handler();
        var (flow, _) = NewFlow(handler);

        await flow.RunAsync(Plan([App("web")]), Ct);

        Assert.True(IndexOf(handler, r => r.Method == HttpMethod.Post && r.Path == "/v1/projects") < PostIndex(handler, "web"));
    }

    // ── skip and exclude ─────────────────────────────────────────────────────

    [Fact]
    public async Task SkipOnAnExistingApp_SendsNothingForIt()
    {
        var lab = new Lab();
        lab.Apps[Id("postgres")] = ["postgres"];
        lab.Listed.Add("postgres");
        var handler = lab.Handler();
        var (flow, log) = NewFlow(handler);

        var result = await flow.RunAsync(Plan([App("postgres"), App("web")], skip: ["postgres"]), Ct);

        Assert.Equal(["web"], Posts(handler));
        Assert.DoesNotContain(handler.Requests, r => r.Path.Contains("postgres") && r.Method == HttpMethod.Post);
        Assert.DoesNotContain(handler.Requests, r => r.Path.Contains($"{Id("postgres")}/deployments"));
        Assert.Equal(AppOutcomeKind.Skipped, result.Outcomes.Single(o => o.Name == "postgres").Kind);
        Assert.Contains("Skipping app", log.All);
        Assert.Contains(Id("postgres"), log.All);
    }

    [Fact]
    public async Task SkipOnAMissingApp_DeploysItLikeAnyOther()
    {
        var lab = new Lab();
        var handler = lab.Handler();
        var (flow, _) = NewFlow(handler);

        var result = await flow.RunAsync(Plan([App("postgres"), App("web")], skip: ["postgres"]), Ct);

        Assert.Equal(["postgres", "web"], Posts(handler).Order().ToList());
        Assert.Equal(AppOutcomeKind.Deployed, result.Outcomes.Single(o => o.Name == "postgres").Kind);
        var post = handler.Requests.Single(r => r.Path == $"/v1/apps/{Id("postgres")}/compose");
        Assert.Equal("*", post.Header("If-None-Match"));
    }

    [Fact]
    public async Task SkipChecksTheAppItself_NotTheList()
    {
        // The list is empty (say, a long one cut short), but the app is there: it is left alone.
        var lab = new Lab();
        lab.Apps[Id("postgres")] = ["postgres"];
        var handler = lab.Handler();
        var (flow, _) = NewFlow(handler);

        await flow.RunAsync(Plan([App("postgres")], skip: ["postgres"]), Ct);

        Assert.Empty(Posts(handler));
    }

    [Fact]
    public async Task WhatWaitsForASkippedApp_DoesNotWaitForADeployOfIt()
    {
        var lab = new Lab();
        lab.Apps[Id("postgres")] = ["postgres"];
        lab.Listed.Add("postgres");
        var handler = lab.Handler();
        var (flow, _) = NewFlow(handler);

        await flow.RunAsync(Plan([App("postgres"), App("cache"), App("web", false, "postgres"), App("job", false, "cache")], skip: ["postgres"], pollMs: 200), Ct);

        // web has nothing left to wait for: it goes in the first wave, with cache.
        Assert.True(PostIndex(handler, "web") < PollIndex(handler, "cache"));
        Assert.True(PostIndex(handler, "job") > PollIndex(handler, "cache"));
    }

    [Fact]
    public async Task Exclude_SendsNothing_AndDoesNotWarnWhenTheAppExists()
    {
        var lab = new Lab();
        lab.Apps[Id("postgres")] = ["postgres"];
        lab.Listed.Add("postgres");
        var handler = lab.Handler();
        var (flow, log) = NewFlow(handler);

        var result = await flow.RunAsync(Plan([App("web")], exclude: ["postgres"]), Ct);

        Assert.Equal(["web"], Posts(handler));
        Assert.DoesNotContain("Warning:", log.All);
        Assert.False(result.HasWarnings);
        var excluded = result.Outcomes.Single(o => o.Name == "postgres");
        Assert.Equal(AppOutcomeKind.Excluded, excluded.Kind);
    }

    [Fact]
    public async Task Exclude_OfAnAppThatDoesNotExist_Warns_NamingIt()
    {
        var lab = new Lab();
        var handler = lab.Handler();
        var (flow, log) = NewFlow(handler);

        var result = await flow.RunAsync(Plan([App("web")], exclude: ["postgres"]), Ct);

        Assert.Equal(["web"], Posts(handler));
        Assert.Contains("Warning: WithCaravanaExclude on 'postgres': no app 'postgres' exists", log.All);
        Assert.True(result.HasWarnings);
    }

    // ── switching layout ─────────────────────────────────────────────────────

    [Fact]
    public async Task AMultiServiceComposeApp_RefusesTheDeploy_BeforeAnythingIsWritten()
    {
        var lab = new Lab { ProjectExists = false };
        lab.Apps["shop"] = ["web", "postgres", "cache"];
        var handler = lab.Handler();
        var (flow, _) = NewFlow(handler);

        var ex = await Assert.ThrowsAsync<CaravanaDeployException>(() => flow.RunAsync(Plan([App("web")]), Ct));

        Assert.Contains("'shop'", ex.Message);
        Assert.Contains("web, postgres, cache", ex.Message);
        Assert.Contains("Switching from one Compose app", ex.Message);
        Assert.Contains("Nothing was sent", ex.Message);
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Post);
    }

    [Fact]
    public async Task ASingleServiceAppAtThatId_IsNotRefused()
    {
        var lab = new Lab();
        lab.Apps["web"] = ["web"];
        var handler = lab.Handler();
        var (flow, _) = NewFlow(handler);

        await flow.RunAsync(Plan([App("web")], composeAppId: "web"), Ct);

        Assert.Equal(["web"], Posts(handler));
    }

    [Fact]
    public async Task NoAppAtThatId_IsNotRefused()
    {
        var lab = new Lab();
        var (flow, _) = NewFlow(lab.Handler());

        var result = await flow.RunAsync(Plan([App("web")]), Ct);

        Assert.Equal(AppOutcomeKind.Deployed, Assert.Single(result.Outcomes).Kind);
    }

    [Fact]
    public async Task AComposeAppOutsideAProjectTokensScope_IsInformation_AndTheDeployGoesOn()
    {
        // The Compose layout's app is in project `default`; a project deploy token for `shop` can't read it
        // (403 token_scope). Every CI run hits this, so it is no warning.
        var lab = new Lab();
        lab.ForbiddenApps.Add("shop");
        var handler = lab.Handler();
        var (flow, log) = NewFlow(handler);

        var result = await flow.RunAsync(Plan([App("web")]), Ct);

        Assert.Equal(["web"], Posts(handler));
        Assert.Contains(log.Messages, m => m.StartsWith("Information:") && m.Contains("Could not check app 'shop'"));
        Assert.DoesNotContain(log.Messages, m => m.StartsWith("Warning:"));
        Assert.False(result.HasWarnings);
    }

    [Fact]
    public async Task AComposeAppAPersonCantRead_IsWarnedAbout_AndTheDeployGoesOn()
    {
        // Any other 403 (a person's token without the right): the check really couldn't run.
        var lab = new Lab { ForbiddenCode = "not_allowed" };
        lab.ForbiddenApps.Add("shop");
        var handler = lab.Handler();
        var (flow, log) = NewFlow(handler);

        await flow.RunAsync(Plan([App("web")]), Ct);

        Assert.Equal(["web"], Posts(handler));
        Assert.Contains(log.Messages, m => m.StartsWith("Warning:") && m.Contains("Could not check app 'shop'"));
    }

    [Fact]
    public async Task ANameThatCantBeAnApp_SkipsTheCheck()
    {
        var lab = new Lab();
        var handler = lab.Handler();
        var (flow, _) = NewFlow(handler);

        await flow.RunAsync(Plan([App("web")], composeAppId: null), Ct);

        Assert.DoesNotContain(handler.Requests, r => r.Path == "/v1/apps/shop");
    }

    // ── failures ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task AFailureInTheFirstWave_LeavesTheNextNotReached_AndSaysWhatWasDone()
    {
        var lab = new Lab();
        lab.Failing.Add("cache");
        var handler = lab.Handler();
        var (flow, _) = NewFlow(handler);

        var ex = await Assert.ThrowsAsync<CaravanaDeployException>(() =>
            flow.RunAsync(Plan([App("cache"), App("db"), App("web", false, "cache", "db")]), Ct)
        );

        Assert.DoesNotContain("web", Posts(handler));
        Assert.Contains("'cache'", ex.Message);
        Assert.Contains(Id("cache"), ex.Message);
        Assert.Contains("cache: failed", ex.Message);
        Assert.Contains("boom in cache", ex.Message);
        // The independent app of the same wave was deployed and stays.
        Assert.Contains("db: deployed", ex.Message);
        Assert.Contains("web: not reached", ex.Message);
    }

    [Fact]
    public async Task AFailureToSend_IsAFailure_NamingTheApp()
    {
        var lab = new Lab();
        lab.RefusedDeploys["cache"] = FakeHandler.Error(HttpStatusCode.BadRequest, "image_not_found", "no such image");
        var (flow, _) = NewFlow(lab.Handler());

        var ex = await Assert.ThrowsAsync<CaravanaDeployException>(() =>
            flow.RunAsync(Plan([App("cache"), App("web", false, "cache")]), Ct)
        );

        Assert.Contains("cache: failed", ex.Message);
        Assert.Contains("image_not_found", ex.Message);
        Assert.Contains("web: not reached", ex.Message);
    }

    [Fact]
    public async Task APlaceThatCouldNotBeChecked_AddsTheTokenHintToAFailure()
    {
        var lab = new Lab { ProjectStatus = 403 };
        lab.RefusedDeploys["cache"] = FakeHandler.Error(HttpStatusCode.Forbidden, "forbidden", "this deploy token covers another app");
        var (flow, _) = NewFlow(lab.Handler());

        var ex = await Assert.ThrowsAsync<CaravanaDeployException>(() => flow.RunAsync(Plan([App("cache")]), Ct));

        Assert.Contains("project deploy token", ex.Message);
        Assert.Contains("deploy token", ex.Message);
    }

    [Fact]
    public async Task AForbiddenList_SaysWhichTokenThisLayoutNeeds()
    {
        var lab = new Lab { ListStatus = 403 };
        var handler = lab.Handler();
        var (flow, _) = NewFlow(handler);

        var ex = await Assert.ThrowsAsync<CaravanaDeployException>(() => flow.RunAsync(Plan([App("web")]), Ct));

        Assert.Contains("project deploy token", ex.Message);
        Assert.Empty(Posts(handler));
    }

    [Fact]
    public async Task ACycle_IsRefused_BeforeAnythingIsSent()
    {
        var lab = new Lab();
        var handler = lab.Handler();
        var (flow, _) = NewFlow(handler);

        var ex = await Assert.ThrowsAsync<CaravanaDeployException>(() =>
            flow.RunAsync(Plan([App("a", false, "b"), App("b", false, "a")]), Ct)
        );

        Assert.Contains("'a'", ex.Message);
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Post);
    }

    // ── hygiene ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task AnAppTheAppHostNoLongerHas_IsWarnedAbout_AndNeverDeleted()
    {
        var lab = new Lab();
        lab.Listed.AddRange(["old-worker", "web", "postgres", "legacy"]);
        lab.Apps[Id("web")] = ["web"];
        lab.Apps[Id("postgres")] = ["postgres"];
        var handler = lab.Handler();
        var (flow, log) = NewFlow(handler);

        var result = await flow.RunAsync(Plan([App("web"), App("postgres")], skip: ["postgres"], exclude: ["legacy"]), Ct);

        Assert.Contains("Warning: App 'old-worker'", log.All);
        Assert.DoesNotContain("App 'web' is in project", log.All);
        Assert.DoesNotContain("App 'postgres' is in project", log.All);
        Assert.DoesNotContain("App 'legacy' is in project", log.All);
        Assert.DoesNotContain(handler.Requests, r => r.Method == HttpMethod.Delete);
        Assert.True(result.HasWarnings);
    }

    [Fact]
    public async Task ANameTwoAppsAnswerTo_IsWarnedAbout_NamingBoth()
    {
        var lab = new Lab();
        lab.Apps[Id("web")] = ["web"];
        lab.Addresses[Id("web")] =
            """[{"service":"web","ports":[8080],"names":["web"],"conflicts":[{"name":"web","app":"other-app","service":"frontend"}]}]""";
        var (flow, log) = NewFlow(lab.Handler());

        var result = await flow.RunAsync(Plan([App("web")]), Ct);

        Assert.Contains("Warning:", log.All);
        Assert.Contains(Id("web"), log.All);
        Assert.Contains("other-app", log.All);
        Assert.Contains("'frontend'", log.All);
        Assert.Contains("'web'", log.All);
        Assert.True(result.HasWarnings);
    }

    [Fact]
    public async Task WithoutConflicts_NothingIsWarnedAbout()
    {
        var lab = new Lab();
        var (flow, log) = NewFlow(lab.Handler());

        var result = await flow.RunAsync(Plan([App("web")]), Ct);

        Assert.DoesNotContain("Warning:", log.All);
        Assert.False(result.HasWarnings);
    }

    [Fact]
    public async Task WithWaitOff_EveryAppIsSentInOrder_WithoutPolling()
    {
        var lab = new Lab();
        var handler = lab.Handler();
        var (flow, _) = NewFlow(handler);

        var result = await flow.RunAsync(Plan([App("web", false, "cache"), App("cache")], wait: false), Ct);

        Assert.Equal(["cache", "web"], Posts(handler));
        Assert.DoesNotContain(handler.Requests, r => r.Path.Contains("/deployments/"));
        Assert.All(result.Outcomes, o => Assert.Equal(AppOutcomeKind.Deployed, o.Kind));
    }

    // ── the server ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Caravana0251_IsRefused_BeforeAnythingIsSent()
    {
        var lab = new Lab { Version = "0.25.1" };
        var handler = lab.Handler();
        var (flow, _) = NewFlow(handler);

        var ex = await Assert.ThrowsAsync<CaravanaDeployException>(() => flow.RunAsync(Plan([App("web")]), Ct));

        Assert.Contains("0.25.2", ex.Message);
        Assert.Contains("0.25.1", ex.Message);
        Assert.Contains("Nothing was sent", ex.Message);
        Assert.Equal(["GET /v1/health"], handler.Requests.Select(r => r.ToString()));
    }

    [Fact]
    public async Task Caravana0252_IsAccepted()
    {
        var lab = new Lab { Version = "0.25.2" };
        var handler = lab.Handler();
        var (flow, _) = NewFlow(handler);

        await flow.RunAsync(Plan([App("web")]), Ct);

        Assert.Equal(["web"], Posts(handler));
    }

    // ── secrets ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task NoSecretValueOrToken_IsLoggedOrThrown_OnSuccess()
    {
        var lab = new Lab();
        var (flow, log) = NewFlow(lab.Handler());

        var result = await flow.RunAsync(Plan([App("db", true), App("web", true, "db")]), Ct);

        Assert.DoesNotContain(Secret, log.All);
        Assert.DoesNotContain(Token, log.All);
        Assert.DoesNotContain(Secret, result.Summary);
        Assert.DoesNotContain(Token, result.Summary);
    }

    [Fact]
    public async Task NoSecretValueOrToken_IsLoggedOrThrown_OnFailure()
    {
        var lab = new Lab();
        lab.Failing.Add("db");
        lab.RefusedDeploys["other"] = FakeHandler.Error(HttpStatusCode.BadRequest, "bad", $"bad {Secret} and {Token}");
        var (flow, log) = NewFlow(lab.Handler());

        var ex = await Assert.ThrowsAsync<CaravanaDeployException>(() =>
            flow.RunAsync(Plan([App("db", true), App("other", true), App("web", true, "db")]), Ct)
        );

        Assert.DoesNotContain(Secret, ex.Message);
        Assert.DoesNotContain(Token, ex.Message);
        Assert.Contains(SecretRedactor.Mask, ex.Message);
        Assert.DoesNotContain(Secret, log.All);
        Assert.DoesNotContain(Token, log.All);
    }

    [Fact]
    public async Task NoSecretValueOrToken_IsInAnExceptionFromTheRefusalOrTheList()
    {
        var forbidden = new Lab { ListStatus = 403 };
        var (flow, log) = NewFlow(forbidden.Handler());

        var ex = await Assert.ThrowsAsync<CaravanaDeployException>(() => flow.RunAsync(Plan([App("web", true)]), Ct));

        Assert.DoesNotContain(Token, ex.Message);
        Assert.DoesNotContain(Token, log.All);
    }
}
