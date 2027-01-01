using System.Net;
using System.Net.Http.Json;
using CloudAgent.Contracts;
using CloudAgent.TestHost;
using Npgsql;
using static CloudAgent.TestHost.TestSession;

namespace CloudAgent.Api.Tests;

[Collection(nameof(ApiFixture))]
public sealed class AgentLoginTests(ApiFixture api)
{
    private const string Installation = "CLAUDE_CODE_OAUTH_TOKEN=token-of-the-agent-0123456789";

    private static async Task<string> StartAsync(TestSession session) =>
        string.Join(",", (await session.StartRunnerAsync()).Login!.Select(v => $"{v.Name}={v.Value}"));

    private static Task ReportAsync(TestSession session, double used) =>
        session.SendAsync(Event(null, new Account(LoginState.Valid, [new AccountLimit("five_hour", "5 hours", used)])));

    private static async Task<double?> UsedAsync(TestSession session) => (await session.AgentAsync()).Account?.Limits?.Single().UsedPercent;

    private async Task<string> StoredAsync()
    {
        await using var connection = new NpgsqlConnection(api.Postgres);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("select string_agg(logins::text, ' ') from logins", connection);
        return $"{await command.ExecuteScalarAsync()}";
    }

    [Fact]
    public async Task The_own_login_counts_and_without_one_that_of_the_installation()
    {
        var session = await api.NewSessionAsync();
        Assert.Equal(Installation, await StartAsync(session));
        Assert.Equal(new AgentLogin(LoginSource.Installation), (await session.AgentAsync()).Login);
        Assert.Equal(LoginSource.Installation, (await session.InfoAsync()).Login);

        // A terminal breaks a long token into lines.
        Assert.Equal(HttpStatusCode.NoContent, await session.StoreLoginAsync(" own-key-\n  of-somebody\n"));
        Assert.Equal((LoginSource.Own, LoginKind.ApiKey), ((await session.AgentAsync()).Login!.Source, (await session.AgentAsync()).Login!.Kind));
        // The running agent still has the one it was started with.
        Assert.Equal(LoginSource.Installation, (await session.InfoAsync()).Login);
        Assert.Equal("ANTHROPIC_API_KEY=own-key-of-somebody", await StartAsync(session));
        Assert.Equal(LoginSource.Own, (await session.InfoAsync()).Login);

        Assert.Equal(HttpStatusCode.NoContent, await session.StoreLoginAsync("own-subscription", LoginKind.Subscription));
        Assert.Equal("CLAUDE_CODE_OAUTH_TOKEN=own-subscription", await StartAsync(session));

        var owner = $"https://login.test {session.User}";
        Assert.Contains(owner, await StoredAsync());
        Assert.Equal(HttpStatusCode.NoContent, await session.RemoveLoginAsync());
        Assert.DoesNotContain(owner, await StoredAsync());
        Assert.Equal(Installation, await StartAsync(session));
    }

    [Fact]
    public async Task No_login_is_readable_in_the_database_or_an_answer_to_a_browser()
    {
        var session = await api.NewSessionAsync();
        using var answer = await session.Browser.PutAsJsonAsync(
            Routes.For(Routes.AgentLogin, "claude"), new NewLogin(LoginKind.ApiKey, "own-key-of-somebody"), ContractJson.Options);
        await session.StartRunnerAsync();
        using var refused = await session.Browser.PutAsJsonAsync(
            Routes.For(Routes.AgentLogin, "other"), new NewLogin(LoginKind.ApiKey, "own-key-of-somebody"), ContractJson.Options);

        var shown = string.Join('\n', await answer.Content.ReadAsStringAsync(), await refused.Content.ReadAsStringAsync(), await StoredAsync(),
            await session.Browser.GetStringAsync(Routes.Settings), await session.Browser.GetStringAsync(Routes.Sessions), $"{await session.AgentAsync()}");
        Assert.DoesNotContain("own-key", shown);
        Assert.DoesNotContain("token-of-the-agent", shown);
    }

    [Fact]
    public async Task Nobody_gets_or_sees_the_login_or_the_limits_of_somebody_else()
    {
        var (one, other, without) = (await api.NewSessionAsync(), await api.NewSessionAsync(), await api.NewSessionAsync());
        await one.StoreLoginAsync("key-of-one");
        await other.StoreLoginAsync("key-of-the-other");
        Assert.Equal("ANTHROPIC_API_KEY=key-of-one", await StartAsync(one));
        Assert.Equal("ANTHROPIC_API_KEY=key-of-the-other", await StartAsync(other));

        await ReportAsync(without, 11);
        await ReportAsync(one, 22);
        await ReportAsync(other, 33);
        Assert.Equal((11, 22, 33), (await UsedAsync(without), await UsedAsync(one), await UsedAsync(other)));
        // Everybody without a login of their own has the same one, so also its limits.
        Assert.Equal(11, await UsedAsync(await api.NewSessionAsync()));
    }

    [Fact]
    public async Task Limits_belong_to_the_login_the_agent_was_started_with()
    {
        var session = await api.NewSessionAsync();
        var without = await api.NewSessionAsync();
        await session.StoreLoginAsync("first-key");
        await ReportAsync(session, 44);
        Assert.Null((await session.AgentAsync()).Account);
        Assert.Equal(44, await UsedAsync(without));

        await session.StartRunnerAsync();
        await ReportAsync(session, 55);
        Assert.Equal((55, 44), (await UsedAsync(session), await UsedAsync(without)));

        // Another one: what the old agent still says about the one before is of no interest to anybody.
        await session.StoreLoginAsync("second-key");
        await ReportAsync(session, 66);
        Assert.Null((await session.AgentAsync()).Account);
        await session.RemoveLoginAsync();
        await ReportAsync(session, 77);
        Assert.Equal((44, 44), (await UsedAsync(session), await UsedAsync(without)));
    }

    [Fact]
    public async Task An_older_runner_goes_on_with_the_login_in_its_pod()
    {
        var session = await api.NewSessionAsync();
        await session.StoreLoginAsync("own-key");
        Assert.Null((await session.StartRunnerAsync(takesLogin: null)).Login);
        Assert.Equal(LoginSource.Installation, (await session.InfoAsync()).Login);
        await ReportAsync(session, 88);
        Assert.Null((await session.AgentAsync()).Account);
    }

    [Fact]
    public async Task The_answer_that_counts_is_the_last_one_to_the_same_start()
    {
        var session = await api.NewSessionAsync();
        await session.StoreLoginAsync("own-key");
        // The first answer came from an older API, or got lost.
        var start = session.StartId;
        Assert.Equal("own-key", (await session.StartRunnerAsync(start)).Login!.Single().Value);
        Assert.Equal(LoginSource.Own, (await session.InfoAsync()).Login);
    }

    [Fact]
    public async Task Without_any_login_no_session_is_started()
    {
        await using var replica = new Replica(api.Postgres, new Dictionary<string, string> { ["Logins:claude:CLAUDE_CODE_OAUTH_TOKEN"] = "" });
        var session = await api.NewSessionAsync();
        session.Connect(replica, replica);
        Assert.Equal(new AgentLogin(LoginSource.None), (await session.AgentAsync()).Login);

        var wanted = new NewSession(Guid.NewGuid(), "claude", new Prompt(Guid.NewGuid(), "Hello"));
        using var refused = await session.Browser.PostAsJsonAsync(Routes.Sessions, wanted, ContractJson.Options);
        Assert.Equal((HttpStatusCode.BadRequest, AgentLogins.Missing), (refused.StatusCode, await refused.Content.ReadAsStringAsync()));
        Assert.Single(await session.SessionsAsync());

        // What runs already has its login. Once asleep, nothing wakes it up.
        async Task<HttpStatusCode> PromptAsync() =>
            await session.BrowserAsync(HttpMethod.Post, Routes.For(Routes.Prompts, session.Id), new Prompt(Guid.NewGuid(), "More"));
        Assert.Equal(HttpStatusCode.NoContent, await PromptAsync());
        await session.BeginTurnAsync();
        await session.SendAsync(Event(1, new Question("q1", "?", [], AskingState.Open)));
        await session.SqlAsync("update sessions set awake = false, runner_start = null, open_turn = null where id = $1");
        Assert.Equal(HttpStatusCode.BadRequest, await PromptAsync());
        Assert.Equal(HttpStatusCode.BadRequest, await session.BrowserAsync(HttpMethod.Post, Routes.For(Routes.Wake, session.Id)));
        Assert.Equal(HttpStatusCode.BadRequest, await session.BrowserAsync(HttpMethod.Post, Routes.For(Routes.Answers, session.Id), new Answer("q1", [])));
        Assert.Equal(SessionState.Asleep, (await session.InfoAsync()).State);

        await session.StoreLoginAsync("own-key");
        Assert.Equal(HttpStatusCode.NoContent, await session.BrowserAsync(HttpMethod.Post, Routes.For(Routes.Answers, session.Id), new Answer("q1", [])));
        using var started = await session.Browser.PostAsJsonAsync(Routes.Sessions, wanted, ContractJson.Options);
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
    }

    [Theory]
    [InlineData("other", LoginKind.ApiKey, "x"), InlineData("opencode", LoginKind.Subscription, "x"), InlineData("claude", LoginKind.Unknown, "x")]
    [InlineData("claude", LoginKind.ApiKey, " \n"), InlineData("claude", LoginKind.ApiKey, null)]
    public async Task What_can_not_be_a_login_is_refused(string agent, LoginKind kind, string? value)
    {
        var session = await api.NewSessionAsync();
        Assert.Equal(HttpStatusCode.BadRequest, await session.BrowserAsync(HttpMethod.Put, Routes.For(Routes.AgentLogin, agent), new NewLogin(kind, value!)));
    }

    [Fact]
    public async Task An_update_keeps_the_newest_limits_for_the_installation()
    {
        var address = new NpgsqlConnectionStringBuilder(api.Postgres) { Database = $"old_{Guid.NewGuid():N}" };
        await ExecuteAsync(api.Postgres, $"create database {address.Database}");
        var scripts = typeof(Database).Assembly;
        foreach (var name in scripts.GetManifestResourceNames().Where(n => n.EndsWith("001.sql") || n.EndsWith("002.sql")).Order())
        {
            using var script = new StreamReader(scripts.GetManifestResourceStream(name)!);
            await ExecuteAsync($"{address}", $"{await script.ReadToEndAsync()}; create table if not exists schema_scripts (name text primary key); insert into schema_scripts values ('{name}')");
        }
        await ExecuteAsync($"{address}", """
            insert into logins (owner, agent, account, updated_at) values
                ('https://login.test a', 'claude', '{"login":"valid","limits":[{"id":"x","label":"x","usedPercent":1}]}', now() - interval '1 day'),
                ('https://login.test b', 'claude', '{"login":"valid","limits":[{"id":"x","label":"x","usedPercent":2}]}', now())
            """);

        await using var replica = new Replica($"{address}");
        var session = await TestSession.CreateAsync($"{address}", replica, replica, start: false, user: "a");
        Assert.Equal(2, await UsedAsync(session));
        Assert.Equal(LoginSource.Installation, (await session.AgentAsync()).Login!.Source);

        static async Task ExecuteAsync(string address, string sql)
        {
            await using var connection = new NpgsqlConnection(address);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }
    }
}
