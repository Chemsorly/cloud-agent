using System.Net;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CloudAgent.Contracts;
using Npgsql;

namespace CloudAgent.TestHost;

/// <summary>A session with its browser and its runner, over HTTP like the real ones.</summary>
public sealed class TestSession
{
    private readonly string _postgres;
    private readonly IReadOnlyList<Guid>? _servers;
    private readonly Guid? _storage;
    private readonly bool _isShared;
    private long _batch;

    private TestSession(string postgres, Replica browser, Replica runner, string user, string prompt, IReadOnlyList<Guid>? servers,
        Guid? storage, bool isShared)
    {
        (_servers, _storage, _isShared) = (servers, storage, isShared);
        FirstPrompt = new Prompt(Guid.NewGuid(), prompt);
        _postgres = postgres;
        User = user;
        Browser = browser.Browser(user);
        Runner = runner.Internal(Key(Id));
    }

    public Guid Id { get; } = Guid.NewGuid();
    public string User { get; }
    public HttpClient Browser { get; private set; }
    public HttpClient Runner { get; private set; }
    public Guid StartId { get; private set; }
    public Prompt FirstPrompt { get; }

    /// <summary>What the API must derive; written down here a second time, because running pods depend on it.</summary>
    public static string Key(Guid session) => Convert.ToHexStringLower(HMACSHA256.HashData(
        Encoding.UTF8.GetBytes(Replica.MasterKey), Encoding.UTF8.GetBytes($"session {session:D}")));

    public static async Task<TestSession> CreateAsync(string postgres, Replica browser, Replica runner, bool start = true, string prompt = "Hello", string? user = null,
        IReadOnlyList<Guid>? servers = null, Guid? storage = null, bool isShared = false)
    {
        var session = new TestSession(postgres, browser, runner, user ?? $"user-{Guid.NewGuid():N}", prompt, servers, storage, isShared);
        (await session.Browser.PostAsJsonAsync(Routes.Sessions, session.New(), ContractJson.Options)).EnsureSuccessStatusCode();
        if (start)
            await session.StartRunnerAsync();
        return session;
    }

    /// <summary>Goes on with other replicas.</summary>
    public void Connect(Replica browser, Replica runner)
    {
        Browser = browser.Browser(User);
        Runner = runner.Internal(Key(Id));
    }

    public NewSession New() => new(Id, "claude", FirstPrompt, Servers: _servers, Storage: _storage, SharedStorage: _isShared ? true : null);

    /// <param name="takesLogin">Null for a runner from before the API gave it the login.</param>
    public async Task<RunnerSession> StartRunnerAsync(Guid? startId = null, bool? takesLogin = true)
    {
        StartId = startId ?? Guid.NewGuid();
        _batch = 0;
        var answer = await Runner.PostAsJsonAsync(
            Routes.For(Routes.RunnerStart, Id), new RunnerStart(StartId, "test", TakesLogin: takesLogin), ContractJson.Options);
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

    /// <summary>All of this user.</summary>
    public async Task<IReadOnlyList<SessionInfo>> SessionsAsync() =>
        (await Browser.GetFromJsonAsync<SessionList>(Routes.Sessions, ContractJson.Options))!.Sessions;

    /// <summary>All of this user.</summary>
    public async Task<IReadOnlyList<StorageInfo>> StoragesAsync() =>
        (await Browser.GetFromJsonAsync<StorageList>(Routes.Storages, ContractJson.Options))!.Storages;

    public async Task<SessionInfo> InfoAsync() => (await SessionsAsync()).Single(s => s.Id == Id);

    /// <summary>What this user is offered for the agent, with its login and limits.</summary>
    public async Task<AgentInfo> AgentAsync()
    {
        await using var stream = await Browser.GetStreamAsync(Routes.SessionsStream);
        await foreach (var part in SseParser.Create(stream).EnumerateAsync())
            return JsonSerializer.Deserialize<SessionListPart>(part.Data, ContractJson.Options)!.Offer!.Agents.Single(a => a.Id == "claude");
        throw new InvalidOperationException("The stream has ended.");
    }

    /// <summary>This user gets a login of their own. Counts from the next start of the runner.</summary>
    public Task<HttpStatusCode> StoreLoginAsync(string value, LoginKind kind = LoginKind.ApiKey) =>
        BrowserAsync(HttpMethod.Put, Routes.For(Routes.AgentLogin, "claude"), new NewLogin(kind, value));

    public Task<HttpStatusCode> RemoveLoginAsync() => BrowserAsync(HttpMethod.Delete, Routes.For(Routes.AgentLogin, "claude"));

    public async Task<IReadOnlyList<InboxItem>> InboxAsync() =>
        (await Runner.GetFromJsonAsync<Inbox>(Routes.For(Routes.RunnerInbox, Id), ContractJson.Options))!.Items;

    /// <summary>The chat log as it is in the database.</summary>
    public async Task<List<SessionEvent>> LogAsync()
    {
        await using var connection = new NpgsqlConnection(_postgres);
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
        if (!log.Select(e => e.Seq).SequenceEqual(Enumerable.Range(1, log.Count).Select(i => (long)i)))
            throw new InvalidOperationException("The log has a gap.");
        return log;
    }

    /// <param name="sql">With $1 for this session.</param>
    public async Task SqlAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_postgres);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.Add(new NpgsqlParameter { Value = Id });
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>All rows with settings as text, as somebody with a copy of the database sees them.</summary>
    public async Task<string> StoredSettingsAsync()
    {
        await using var connection = new NpgsqlConnection(_postgres);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("select string_agg(value::text, '') from settings", connection);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>What is in progress, as it is in the database.</summary>
    public async Task<IReadOnlyList<EventData>> DraftAsync()
    {
        await using var connection = new NpgsqlConnection(_postgres);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("select items::text from drafts where session = $1", connection);
        command.Parameters.Add(new NpgsqlParameter { Value = Id });
        return await command.ExecuteScalarAsync() is string items
            ? [.. JsonSerializer.Deserialize<Entry[]>(items, ContractJson.Options)!.Select(e => e.Read()!)]
            : [];
    }
}
