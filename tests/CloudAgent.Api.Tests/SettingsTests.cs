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
        // The header belongs to the server it was given for.
        Assert.Equal("The value of Authorization is missing.",
            await StoreAsync(session, shown with { Servers = [shown.Servers[0] with { Name = "other" }] }));
        Assert.Equal(2, (await ReadAsync(session)).Variables.Count);
    }

    [Theory]
    [InlineData("no spaces please", "A", "https://example.com"), InlineData("ok", "1A", "https://example.com"), InlineData("ok", "HOME", "https://example.com")]
    [InlineData("ok", "A", "file:///etc"), InlineData("ok", "A", " "), InlineData("ok", "B", "https://example.com")]
    public async Task Impossible_names_and_addresses_are_refused(string server, string variable, string address)
    {
        var session = await api.NewSessionAsync();
        Assert.NotEmpty((await StoreAsync(session, new UserSettings("", [new McpServer(server, McpTransport.Http, address)],
            [new Variable(variable, "x"), new Variable("b", "x")]))) ?? "");
    }
}
