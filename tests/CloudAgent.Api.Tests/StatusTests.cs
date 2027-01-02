using System.Net;
using System.Net.Http.Json;
using CloudAgent.Contracts;
using CloudAgent.TestHost;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace CloudAgent.Api.Tests;

[Collection(nameof(ApiFixture))]
public sealed class StatusTests(ApiFixture api)
{
    private const string Key = "status-key-for-tests-with-32-characters";

    /// <summary>With a status key, on a database of its own: the sessions of other tests would be counted too.</summary>
    private async Task<(Replica Replica, string Database)> StartAsync()
    {
        var name = $"test_{Guid.NewGuid():N}";
        await using (var connection = new NpgsqlConnection(api.Postgres))
        {
            await connection.OpenAsync();
            await connection.ExecuteAsync($"create database {name}", [], CancellationToken.None);
        }
        var database = new NpgsqlConnectionStringBuilder(api.Postgres) { Database = name }.ToString();
        var settings = new Dictionary<string, string> { ["StatusKey"] = Key };
        return (await Task.Run(() => new Replica(database, settings)), database);
    }

    /// <param name="key">Null for a call without the header.</param>
    private static HttpClient Dashboard(Replica replica, string? key)
    {
        var client = replica.Browser(null);
        if (key is not null)
            client.DefaultRequestHeaders.Add(Routes.StatusKeyHeader, key);
        return client;
    }

    [Fact]
    public async Task The_summary_counts_sessions_by_what_they_do()
    {
        var (replica, database) = await StartAsync();
        await using var disposing = replica;
        using var dashboard = Dashboard(replica, Key);
        Assert.Equal("""{"working":0,"needsYou":0,"awake":0,"asleep":0}""", await dashboard.GetStringAsync(Routes.StatusSummary));

        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync();
        Task AddAsync(bool awake, PodState pod = PodState.None, bool runner = false, int? turn = null, bool asking = false,
            bool deleted = false, string owner = "somebody") => connection.ExecuteAsync(
            """
            with storage as (insert into storages (id, owner, size_gi, holder) values ($1, $2, 5, $1))
            insert into sessions (id, owner, agent, machine, awake, pod_state, runner_start, open_turn, open_askings, deleted_at, storage)
            values ($1, $2, 'claude', '{}', $3, $4, $5, $6, $7, $8, $1)
            """,
            [
                Guid.NewGuid(), owner, awake, $"{pod}", runner ? Guid.NewGuid() : null, turn, asking ? new[] { "q1" } : [],
                deleted ? DateTimeOffset.UtcNow : null
            ], CancellationToken.None);

        // Asleep, whatever is left over from before. A question still waits for its answer.
        await AddAsync(awake: false);
        await AddAsync(awake: false, PodState.CantStart);
        await AddAsync(awake: false, asking: true);
        // Only awake.
        await AddAsync(awake: true, PodState.Ready, runner: true);
        // Working: starting, also with a question from before, or in a turn.
        await AddAsync(awake: true);
        await AddAsync(awake: true, PodState.Starting, asking: true);
        await AddAsync(awake: true, PodState.Ready, runner: true, turn: 1);
        await AddAsync(awake: true, PodState.Ready, runner: true, turn: 1);
        await AddAsync(awake: true, PodState.Ready, runner: true, turn: 1, owner: "somebody else");
        // Needs somebody: a question, or a pod that can't start. Both also in a turn.
        await AddAsync(awake: true, PodState.Ready, runner: true, turn: 1, asking: true);
        await AddAsync(awake: true, PodState.Ready, runner: true, asking: true);
        await AddAsync(awake: true, PodState.CantStart);
        await AddAsync(awake: true, PodState.CantStart, runner: true, turn: 1);
        // Deleted.
        await AddAsync(awake: false, deleted: true);
        await AddAsync(awake: true, PodState.Ready, runner: true, turn: 1, deleted: true);

        var answer = await dashboard.GetAsync(Routes.StatusSummary);

        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        Assert.True(answer.Headers.CacheControl!.NoStore);
        Assert.Equal("""{"working":5,"needsYou":5,"awake":10,"asleep":3}""", await answer.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Without_a_key_in_the_settings_there_is_no_summary()
    {
        // The replicas of the fixture have none.
        foreach (var key in (string?[])[null, "", Key])
        {
            using var dashboard = Dashboard(api.Replicas[0], key);
            var summary = await dashboard.GetAsync(Routes.StatusSummary);
            var unknown = await dashboard.GetAsync("/status/something-else");

            Assert.Equal(unknown.StatusCode, summary.StatusCode);
            Assert.Equal(unknown.Content.Headers.ContentType, summary.Content.Headers.ContentType);
            Assert.Equal(await unknown.Content.ReadAsStringAsync(), await summary.Content.ReadAsStringAsync());
        }
    }

    [Fact]
    public async Task A_wrong_or_missing_key_is_refused()
    {
        var (replica, _) = await StartAsync();
        await using var disposing = replica;
        foreach (var key in (string?[])[null, "", "wrong", Key[..^1], Key + "x", Key.ToUpperInvariant()])
        {
            using var dashboard = Dashboard(replica, key);
            Assert.Equal((key, HttpStatusCode.Unauthorized), (key, (await dashboard.GetAsync(Routes.StatusSummary)).StatusCode));
        }

        // Only in its own header.
        using var bearer = replica.Browser(null);
        bearer.DefaultRequestHeaders.Authorization = new("Bearer", Key);
        Assert.Equal(HttpStatusCode.Unauthorized, (await bearer.GetAsync(Routes.StatusSummary)).StatusCode);
    }

    [Fact]
    public async Task The_key_opens_nothing_else()
    {
        var (replica, _) = await StartAsync();
        await using var disposing = replica;
        using var dashboard = Dashboard(replica, Key);
        Assert.Equal(HttpStatusCode.Unauthorized, (await dashboard.GetAsync(Routes.Sessions)).StatusCode);

        using var controller = replica.Internal(Key);
        Assert.Equal(HttpStatusCode.Unauthorized, (await controller.PostAsJsonAsync(Routes.Controller, new ControllerReport([]), ContractJson.Options)).StatusCode);

        // And the summary is not on the internal port.
        controller.DefaultRequestHeaders.Add(Routes.StatusKeyHeader, Key);
        Assert.Equal(HttpStatusCode.NotFound, (await controller.GetAsync(Routes.StatusSummary)).StatusCode);
    }

    [Fact]
    public async Task A_login_is_not_enough()
    {
        var (replica, _) = await StartAsync();
        await using var disposing = replica;
        using var browser = replica.Browser("somebody");

        Assert.Equal(HttpStatusCode.Unauthorized, (await browser.GetAsync(Routes.StatusSummary)).StatusCode);
    }

    [Theory]
    [InlineData(0, true), InlineData(31, false), InlineData(32, true)]
    public void A_status_key_is_empty_or_has_at_least_32_characters(int length, bool starts)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Postgres"] = "not-used",
            ["MasterKey"] = Replica.MasterKey,
            ["ControllerKey"] = Replica.ControllerKey,
            ["Agents:0"] = "claude",
            ["Login:Authority"] = "http://localhost/not-used",
            ["Login:ClientSecret"] = "not-used",
            ["Login:Group"] = "not-used",
            ["StatusKey"] = new string('k', length)
        }).Build();

        var refused = Record.Exception(() => ApiSettings.From(configuration));

        if (starts)
            Assert.Null(refused);
        else
            Assert.Contains("StatusKey", Assert.IsType<InvalidOperationException>(refused).Message);
    }
}
