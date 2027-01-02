using System.Net;
using System.Net.Http.Json;
using CloudAgent.Contracts;
using CloudAgent.TestHost;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace CloudAgent.Api.Tests;

/// <summary>These go through all endpoints there are, so a new one is covered without a new test.</summary>
[Collection(nameof(ApiFixture))]
public sealed class AccessTests(ApiFixture api)
{
    private List<(HttpMethod Method, string Route, Caller? Caller)> Endpoints() =>
        [.. api.Replicas[0].Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            // Only in development, for files that are missing in the build.
            .Where(e => e.RoutePattern.RawText != "{**path:file}")
            .SelectMany(e =>
            e.Metadata.GetRequiredMetadata<HttpMethodMetadata>().HttpMethods.Select(m =>
                (new HttpMethod(m), e.RoutePattern.RawText!, e.Metadata.GetMetadata<CallerMetadata>()?.Caller)))];

    private static async Task<HttpResponseMessage> CallAsync(HttpClient client, HttpMethod method, string route, Guid session)
    {
        var address = route.Replace("{session}", $"{session}").Replace("{storage}", $"{Guid.NewGuid()}").Replace("{prompt}", $"{Guid.NewGuid()}").Replace("{file}", $"{Guid.NewGuid()}")
            .Replace("{agent}", "claude");
        if (route == Routes.Events)
            address += "?before=10";
        if (route == Routes.File)
            address += "?name=a.txt";
        Assert.DoesNotContain('{', address);
        // One body that is complete enough for every call.
        var content = JsonContent.Create(new
        {
            id = Guid.NewGuid(), agent = "claude", text = "Hello", prompt = new { id = Guid.NewGuid(), text = "Hello" },
            askingId = "q1", kind = "apiKey", value = "x", model = "haiku", name = "New", cpuRequest = 1, cpuLimit = 1, memoryRequestMi = 1024, memoryLimitMi = 1024, driveGi = 10, root = false, startId = Guid.NewGuid(), version = "1", number = 1, seq = 1,
            events = Array.Empty<object>(), draft = Array.Empty<object>(), sessions = Array.Empty<object>()
        });
        return await client.SendAsync(new HttpRequestMessage(method, address)
        {
            Content = method == HttpMethod.Get || method == HttpMethod.Delete ? null : content
        });
    }

    [Fact]
    public async Task Another_site_can_not_change_anything_with_the_cookie_of_a_browser()
    {
        var session = await api.NewSessionAsync();
        session.Browser.DefaultRequestHeaders.Remove(Routes.OwnHeader);
        foreach (var (method, route, _) in Endpoints().Where(e => e.Caller == Caller.Browser && e.Method != HttpMethod.Get))
            Assert.Equal(HttpStatusCode.Unauthorized, (await CallAsync(session.Browser, method, route, session.Id)).StatusCode);
    }

    [Fact]
    public async Task What_the_api_answers_can_not_run_as_a_page()
    {
        using var client = api.Replicas[0].Browser(null);
        Assert.StartsWith("default-src 'none'", (await client.GetAsync("/health")).Headers.GetValues("Content-Security-Policy").Single());
        var page = (await client.GetAsync("/s/anything")).Headers.GetValues("Content-Security-Policy").Single();
        Assert.StartsWith("default-src 'none'; script-src 'self' 'wasm-unsafe-eval' 'sha256-", page);
        Assert.DoesNotContain("unsafe-inline", page);
        Assert.True((await client.GetAsync(Routes.Sessions)).Headers.CacheControl!.NoStore);
    }

    [Fact]
    public async Task A_login_server_that_is_away_leads_to_a_page_that_says_so()
    {
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        var answer = await client.GetAsync($"http://localhost:{api.Replicas[0].PublicPort}{Routes.Login}");
        Assert.Equal("/no-access?failed=true", answer.Headers.Location?.ToString());
    }

    [Fact]
    public async Task The_way_back_from_the_login_reads_no_form()
    {
        using var client = api.Replicas[0].Browser(null);
        var answer = await client.PostAsync("/signin-oidc", new FormUrlEncodedContent([KeyValuePair.Create("state", "x")]));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, answer.StatusCode);
    }

    [Fact]
    public void Every_endpoint_says_who_may_call_it() => Assert.All(Endpoints(), e => Assert.NotNull(e.Caller));

    [Fact]
    public async Task Every_endpoint_is_only_on_its_own_port()
    {
        var session = await api.NewSessionAsync();
        var replica = api.Replicas[0];
        foreach (var (method, route, caller) in Endpoints().Where(e => e.Caller != Caller.Anyone))
        {
            // With everything a caller could have, only on the wrong port.
            var key = caller == Caller.Controller ? Replica.ControllerKey : TestSession.Key(session.Id);
            using var client = caller == Caller.Browser ? replica.Internal(key) : replica.Browser(session.User);
            client.DefaultRequestHeaders.Remove(TestLogin.Header);
            client.DefaultRequestHeaders.Add(TestLogin.Header, session.User);
            client.DefaultRequestHeaders.Authorization = new("Bearer", key);
            client.DefaultRequestHeaders.Host = $"localhost:{(caller == Caller.Browser ? replica.PublicPort : replica.InternalPort)}";

            Assert.Equal((route, HttpStatusCode.NotFound), (route, (await CallAsync(client, method, route, session.Id)).StatusCode));
        }
    }

    [Fact]
    public async Task Every_endpoint_refuses_a_caller_without_proof()
    {
        var session = await api.NewSessionAsync();
        var other = await api.NewSessionAsync();
        foreach (var (method, route, caller) in Endpoints().Where(e => e.Caller != Caller.Anyone))
        {
            // For internal calls also with the keys of others: another session, or the other kind of caller.
            string?[] wrong = caller switch
            {
                Caller.Browser => [null],
                Caller.Runner => [null, "", TestSession.Key(other.Id), Replica.ControllerKey, Replica.MasterKey],
                _ => [null, "", TestSession.Key(session.Id), Replica.MasterKey]
            };
            foreach (var key in wrong)
            {
                using var client = caller == Caller.Browser ? api.Replicas[0].Browser(null) : api.Replicas[0].Internal(key);
                Assert.Equal((route, HttpStatusCode.Unauthorized),
                    (route, (await CallAsync(client, method, route, session.Id)).StatusCode));
            }
        }
    }

    [Fact]
    public async Task No_endpoint_gives_away_a_session_of_somebody_else()
    {
        var session = await api.NewSessionAsync();
        await session.BeginTurnAsync();
        await session.SendAsync(TestSession.Event(1, new Question("q1", "?", [], AskingState.Open)));
        var before = (await session.LogAsync()).Count;
        using var stranger = api.Replicas[0].Browser("stranger");

        foreach (var (method, route, _) in Endpoints().Where(e => e.Caller == Caller.Browser && e.Route.Contains("{session}")))
            Assert.Equal((route, HttpStatusCode.NotFound),
                (route, (await CallAsync(stranger, method, route, session.Id)).StatusCode));

        Assert.DoesNotContain($"{session.Id}", await stranger.GetStringAsync(Routes.Sessions));
        var taken = await stranger.PostAsJsonAsync(Routes.Sessions, session.New(), ContractJson.Options);
        Assert.Equal(HttpStatusCode.Conflict, taken.StatusCode);
        Assert.DoesNotContain("claude", await taken.Content.ReadAsStringAsync());
        Assert.Equal(before, (await session.LogAsync()).Count);
        Assert.Empty(await session.InboxAsync());
    }

    [Fact]
    public async Task The_web_app_is_public_but_not_on_the_internal_port()
    {
        using var browser = api.Replicas[0].Browser(null);
        var page = await browser.GetAsync("/s/some-session");
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("<div id=\"app\">", html);
        Assert.True(page.Headers.CacheControl!.NoCache);
        Assert.NotEmpty(page.Headers.GetValues(Routes.VersionHeader));

        // The names in the page have a hash.
        var script = await browser.GetAsync(System.Text.RegularExpressions.Regex.Match(html, "app\\.\\w+\\.js").Value);
        Assert.Equal(HttpStatusCode.OK, script.StatusCode);

        using var runner = api.Replicas[0].Internal(null);
        Assert.Equal(HttpStatusCode.NotFound, (await runner.GetAsync("/")).StatusCode);
    }

    [Fact]
    public async Task The_icon_has_a_fixed_address_and_other_sites_may_show_it()
    {
        using var browser = api.Replicas[0].Browser(null);
        var icon = await browser.GetAsync("/favicon.svg");

        Assert.Equal(HttpStatusCode.OK, icon.StatusCode);
        Assert.Equal("image/svg+xml", icon.Content.Headers.ContentType?.MediaType);
        Assert.Equal("cross-origin", Assert.Single(icon.Headers.GetValues("Cross-Origin-Resource-Policy")));

        var page = await browser.GetAsync("/");
        Assert.Contains("href=\"favicon.svg\"", await page.Content.ReadAsStringAsync());
        Assert.Equal("same-origin", Assert.Single(page.Headers.GetValues("Cross-Origin-Resource-Policy")));
    }

    [Fact]
    public async Task The_controller_gets_the_key_of_a_session_that_is_awake()
    {
        var session = await api.NewSessionAsync();
        using var controller = api.Replicas[0].Internal(Replica.ControllerKey);

        var answer = await controller.PostAsJsonAsync(Routes.Controller, new ControllerReport([]), ContractJson.Options);
        var plan = await answer.Content.ReadFromJsonAsync<ControllerPlan>(ContractJson.Options);

        var wanted = Assert.Single(plan!.Sessions, s => s.SessionId == session.Id);
        Assert.Equal((WantedState.Awake, "claude", TestSession.Key(session.Id)), (wanted.State, wanted.Agent, wanted.RunnerKey));
        Assert.Equal(4096, wanted.Machine.MemoryLimitMi);
    }
}
