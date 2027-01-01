using System.Net;
using System.Net.Http.Json;
using CloudAgent.Contracts;
using CloudAgent.TestHost;

namespace CloudAgent.Api.Tests;

[Collection(nameof(ApiFixture))]
public sealed class SettingsTests(ApiFixture api)
{
    private static readonly UserSettings Some = new("Short answers.",
        [new McpServer("github", McpTransport.Http, "https://example.com/mcp", [new Variable("Authorization", "Bearer abc")])],
        [new Variable("GH_TOKEN", "secret-1"), new Variable("OTHER", "secret-2")]);

    private static async Task<string?> StoreAsync(TestSession session, UserSettings settings)
    {
        var answer = await session.Browser.PutAsJsonAsync(Routes.Settings, settings, ContractJson.Options);
        return answer.StatusCode == HttpStatusCode.NoContent ? null : await answer.Content.ReadAsStringAsync();
    }

    private static async Task<UserSettings> ReadAsync(TestSession session) =>
        (await session.Browser.GetFromJsonAsync<UserSettings>(Routes.Settings, ContractJson.Options))!;

    [Fact]
    public async Task Only_the_runner_gets_the_values_back()
    {
        var session = await api.NewSessionAsync();
        Assert.Null(await StoreAsync(session, Some));

        var shown = await session.Browser.GetStringAsync(Routes.Settings);
        var stored = await session.StoredSettingsAsync();
        foreach (var value in new[] { "secret-1", "secret-2", "Bearer abc" })
        {
            Assert.DoesNotContain(value, shown);
            Assert.DoesNotContain(value, stored);
        }
        Assert.Contains("GH_TOKEN", stored);
        Assert.Contains("GH_TOKEN", shown);

        var runner = (await session.StartRunnerAsync()).Settings!;
        Assert.Equal(["secret-1", "secret-2"], runner.Variables.Select(v => v.Value));
        Assert.Equal(("Short answers.", "Bearer abc"), (runner.Instructions, runner.Servers.Single().Values!.Single().Value));

        var stranger = await api.NewSessionAsync();
        Assert.Equal("", (await ReadAsync(stranger)).Instructions);
        Assert.Empty((await stranger.StartRunnerAsync()).Settings!.Variables);
    }

    [Fact]
    public async Task What_a_browser_sends_without_a_value_stays_as_it_was()
    {
        var session = await api.NewSessionAsync();
        Assert.Null(await StoreAsync(session, Some));
        var shown = await ReadAsync(session);

        Assert.Null(await StoreAsync(session, shown with { Variables = [shown.Variables[1], new Variable("NEW", "secret-3")] }));
        var runner = (await session.StartRunnerAsync()).Settings!;
        Assert.Equal([("OTHER", "secret-2"), ("NEW", "secret-3")], runner.Variables.Select(v => (v.Name, v.Value!)));
        Assert.Equal("Bearer abc", runner.Servers.Single().Values!.Single().Value);

        Assert.Equal("The value of GONE is missing.", await StoreAsync(session, shown with { Variables = [new Variable("GONE")] }));
        // The header belongs to the server it was given for, whatever that is called.
        Assert.Equal("The value of Authorization is missing.",
            await StoreAsync(session, shown with { Servers = [shown.Servers[0] with { Name = "other", Id = Guid.NewGuid() }] }));
        Assert.Equal(2, (await ReadAsync(session)).Variables.Count);
        shown = await ReadAsync(session);
        Assert.Null(await StoreAsync(session, shown with { Servers = [shown.Servers[0] with { Name = "other" }] }));
        Assert.Equal(("other", "Bearer abc"), await ServerAsync(session));
        // A browser with the version before this one sends no ids.
        Assert.Null(await StoreAsync(session, shown with { Servers = [shown.Servers[0] with { Name = "other", Id = null }] }));
        Assert.Equal(("other", "Bearer abc"), await ServerAsync(session));

        static async Task<(string, string?)> ServerAsync(TestSession session) =>
            (await session.StartRunnerAsync()).Settings!.Servers.Single() is var server ? (server.Name, server.Values!.Single().Value) : default;
    }

    [Fact]
    public async Task A_stored_secret_never_becomes_a_value_that_is_shown()
    {
        var session = await api.NewSessionAsync();
        var server = new McpServer("github", McpTransport.Http, "https://example.com/mcp",
            [new Variable("Authorization", "Bearer abc"), new Variable("X-Readonly", "true", IsPlain: true)], Guid.NewGuid());
        Assert.Null(await StoreAsync(session, new UserSettings("", [server], [])));

        var shown = (await ReadAsync(session)).Servers.Single();
        Assert.Equal([null, "true"], shown.Values!.Select(v => v.Value));

        var asPlain = shown with { Values = [shown.Values![0] with { IsPlain = true }] };
        Assert.Equal("The value of Authorization is missing.", await StoreAsync(session, new UserSettings("", [asPlain], [])));
        var asSecret = shown with { Values = [shown.Values[1] with { IsPlain = null, Value = null }] };
        Assert.Null(await StoreAsync(session, new UserSettings("", [asSecret], [])));
        Assert.Null((await ReadAsync(session)).Servers.Single().Values!.Single().Value);
    }

    [Fact]
    public async Task A_session_gets_only_the_servers_that_were_chosen_for_it()
    {
        // From before there was a choice.
        var all = await api.NewSessionAsync();
        var (github, grafana) = (Guid.NewGuid(), Guid.NewGuid());
        var settings = new UserSettings("",
        [
            new McpServer("github", McpTransport.Http, "https://example.com/mcp", [new Variable("Authorization", "Bearer abc", PassedAs: "GH_TOKEN")], github, "Be careful."),
            new McpServer("grafana", McpTransport.Stdio, "uvx grafana", [new Variable("TOKEN", "xyz")], grafana)
        ], [new Variable("GH_TOKEN", "of-all-sessions"), new Variable("OTHER", "o")]);
        Assert.Null(await StoreAsync(all, settings));

        async Task<TestSession> NewAsync(params Guid[] servers) =>
            await TestSession.CreateAsync(api.Postgres, api.Replicas[0], api.Replicas[1], start: false, user: all.User, servers: servers);
        static async Task<(string Servers, string Variables)> StartAsync(TestSession session)
        {
            var got = (await session.StartRunnerAsync()).Settings!;
            return (string.Join(",", got.Servers.Select(s => s.Name)), string.Join(",", got.Variables.OrderBy(v => v.Name).Select(v => $"{v.Name}={v.Value}")));
        }

        var one = await NewAsync(github, Guid.NewGuid());
        Assert.Equal(("github,grafana", "GH_TOKEN=abc,OTHER=o"), await StartAsync(all));
        Assert.Equal(("github", "GH_TOKEN=abc,OTHER=o"), await StartAsync(one));
        Assert.Equal(("grafana", "GH_TOKEN=of-all-sessions,OTHER=o"), await StartAsync(await NewAsync(grafana)));
        Assert.Equal(("", "GH_TOKEN=of-all-sessions,OTHER=o"), await StartAsync(await NewAsync()));
        Assert.Null((await all.InfoAsync()).Servers);
        Assert.Equal(github, (await one.InfoAsync()).Servers![0]);

        // The session knows which ones, not what they were.
        var shown = await ReadAsync(all);
        Assert.Null(await StoreAsync(all, shown with { Servers = [shown.Servers[0] with { Name = "gh", Values = [new Variable("Authorization", "Bearer new")] }] }));
        Assert.Equal(("gh", "GH_TOKEN=of-all-sessions,OTHER=o"), await StartAsync(one));
    }

    [Theory]
    [InlineData("no spaces please", "A", "https://example.com"), InlineData("ok", "1A", "https://example.com"), InlineData("ok", "HOME", "https://example.com")]
    [InlineData("ok", "A", "file:///etc"), InlineData("ok", "A", " "), InlineData("ok", "B", "https://example.com")]
    public async Task Impossible_names_and_addresses_are_refused(string server, string variable, string address)
    {
        var session = await api.NewSessionAsync();
        Assert.NotEmpty((await StoreAsync(session, new UserSettings("", [new McpServer(server, McpTransport.Http, address)],
            [new Variable(variable, "x"), new Variable("b", "x")]))) ?? "");
        if (variable is not "A" and not "B")
            Assert.NotEmpty((await StoreAsync(session, new UserSettings("", [new McpServer("ok", McpTransport.Http, "https://example.com",
                [new Variable("Authorization", "x", PassedAs: variable)])], []))) ?? "");
    }
}
