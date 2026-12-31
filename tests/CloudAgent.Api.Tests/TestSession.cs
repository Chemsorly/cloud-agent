using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudAgent.Contracts;
using Npgsql;

namespace CloudAgent.Api.Tests;

/// <summary>A session with its browser and its runner, over HTTP like the real ones.</summary>
internal sealed class TestSession
{
    private readonly ApiFixture _api;
    private long _batch;

    private TestSession(ApiFixture api, string user)
    {
        _api = api;
        User = user;
        Browser = api.Replicas[0].Browser(user);
        Runner = api.Replicas[1].Internal(Key(Id));
    }

    public Guid Id { get; } = Guid.NewGuid();
    public string User { get; }
    public HttpClient Browser { get; }
    public HttpClient Runner { get; }
    public Guid StartId { get; private set; }
    public Prompt FirstPrompt { get; } = new(Guid.NewGuid(), "Hello");

    /// <summary>What the API must derive; written down here a second time, because running pods depend on it.</summary>
    public static string Key(Guid session) => Convert.ToHexStringLower(HMACSHA256.HashData(
        Encoding.UTF8.GetBytes(ApiFixture.MasterKey), Encoding.UTF8.GetBytes($"session {session:D}")));

    public static async Task<TestSession> CreateAsync(ApiFixture api, bool start = true)
    {
        var session = new TestSession(api, $"user-{Guid.NewGuid():N}");
        (await session.Browser.PostAsJsonAsync(Routes.Sessions, session.New(), ContractJson.Options)).EnsureSuccessStatusCode();
        if (start)
            await session.StartRunnerAsync();
        return session;
    }

    public NewSession New() => new(Id, "claude", FirstPrompt);

    public async Task<RunnerSession> StartRunnerAsync(Guid? startId = null)
    {
        StartId = startId ?? Guid.NewGuid();
        _batch = 0;
        var answer = await Runner.PostAsJsonAsync(
            Routes.For(Routes.RunnerStart, Id), new RunnerStart(StartId, "test"), ContractJson.Options);
        return (await answer.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<RunnerSession>(ContractJson.Options))!;
    }

    public static RunnerEvent Event(int? turn, EventData data) => new(DateTimeOffset.UtcNow, turn, data.Type, data.ToJson());

    public RunnerBatch Batch(params RunnerEvent[] events) => new(StartId, ++_batch, events, []);

    public Task<HttpResponseMessage> PostAsync(RunnerBatch batch, HttpClient? runner = null) =>
        (runner ?? Runner).PostAsJsonAsync(Routes.For(Routes.RunnerBatches, Id), batch, ContractJson.Options);

    public async Task<BatchResult> SendAsync(RunnerBatch batch) =>
        (await (await PostAsync(batch)).EnsureSuccessStatusCode().Content.ReadFromJsonAsync<BatchResult>(ContractJson.Options))!;

    public Task<BatchResult> SendAsync(params RunnerEvent[] events) => SendAsync(Batch(events));

    /// <summary>The runner takes the first prompt.</summary>
    public Task<BatchResult> BeginTurnAsync(int turn = 1) => SendAsync(Event(turn, new TurnStarted(FirstPrompt)));

    public async Task<HttpStatusCode> BrowserAsync(HttpMethod method, string address, object? content = null)
    {
        using var request = new HttpRequestMessage(method, address);
        if (content is not null)
            request.Content = JsonContent.Create(content, content.GetType(), options: ContractJson.Options);
        return (await Browser.SendAsync(request)).StatusCode;
    }

    public async Task<SessionInfo> InfoAsync() =>
        (await Browser.GetFromJsonAsync<SessionList>(Routes.Sessions, ContractJson.Options))!.Sessions.Single(s => s.Id == Id);

    public async Task<IReadOnlyList<InboxItem>> InboxAsync() =>
        (await Runner.GetFromJsonAsync<Inbox>(Routes.For(Routes.RunnerInbox, Id), ContractJson.Options))!.Items;

    /// <summary>The chat log as it is in the database.</summary>
    public async Task<List<SessionEvent>> LogAsync()
    {
        await using var connection = new NpgsqlConnection(_api.Postgres);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "select seq, time, turn, type, data from events where session = $1 order by seq", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = Id });
        await using var reader = await command.ExecuteReaderAsync();
        var log = new List<SessionEvent>();
        while (await reader.ReadAsync())
            log.Add(new SessionEvent(reader.GetInt64(0), reader.GetFieldValue<DateTimeOffset>(1),
                reader.IsDBNull(2) ? null : reader.GetInt32(2), reader.GetString(3),
                JsonDocument.Parse(reader.GetString(4)).RootElement));
        // Without gaps, always.
        Assert.Equal(Enumerable.Range(1, log.Count).Select(i => (long)i), log.Select(e => e.Seq));
        return log;
    }
}
