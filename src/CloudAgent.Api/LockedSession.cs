using System.Text.Json;
using CloudAgent.Contracts;
using Npgsql;

namespace CloudAgent.Api;

internal enum Restart { AfterTurn, Now }

/// <summary>
/// One session, locked for a change. Everything that changes a session goes through here, so changes happen one after the
/// other, on all replicas. Nothing is stored before <see cref="SaveAsync"/>.
/// </summary>
internal sealed class LockedSession : IAsyncDisposable
{
    private readonly NpgsqlTransaction _transaction;
    private readonly List<SessionEvent> _events = [];

    private LockedSession(NpgsqlConnection connection, NpgsqlTransaction transaction, NpgsqlDataReader row)
    {
        Connection = connection;
        _transaction = transaction;
        Id = row.Get<Guid>("id");
        Owner = row.Get<string>("owner")!;
        Agent = row.Get<string>("agent")!;
        Name = row.Get<string>("name");
        IsNameChosen = row.Get<bool>("name_chosen");
        HasStarted = row.Get<bool>("has_started");
        Restart = row.Get<string>("restart") is { } restart ? Enum.Parse<Restart>(restart) : null;
        Model = row.Get<string>("model");
        Effort = row.Get<string>("effort");
        Machine = MachineOf(row);
        Storage = row.Get<Guid>("storage");
        Servers = row.Get<Guid[]>("servers");
        Login = row.Get<Guid?>("login");
        Awake = row.Get<bool>("awake");
        WokenAt = row.Get<DateTimeOffset?>("woken_at");
        LastSeq = row.Get<long>("last_seq");
        LastTurn = row.Get<int>("last_turn");
        OpenTurn = row.Get<int?>("open_turn");
        TurnSince = row.Get<DateTimeOffset?>("turn_since");
        LastEnd = row.Get<string>("last_end") is { } end ? Enum.Parse<TurnEnd>(end) : null;
        LastLine = row.Get<string>("last_line");
        OpenAskings = [.. row.Get<string[]>("open_askings")!];
        RunnerStart = row.Get<Guid?>("runner_start");
        RunnerBatch = row.Get<long>("runner_batch");
        RunnerUrl = row.Get<string>("runner_url");
        PodState = Enum.Parse<PodState>(row.Get<string>("pod_state")!);
        PodProblem = row.Get<string>("pod_problem") is { } problem ? Enum.Parse<PodProblem>(problem) : null;
        PodDetail = row.Get<string>("pod_detail");
        MemoryOutAt = row.Get<DateTimeOffset?>("memory_out_at");
    }

    public NpgsqlConnection Connection { get; }
    public Guid Id { get; }
    public string Owner { get; }
    public string Agent { get; }
    public Machine Machine { get; set; }

    /// <summary>Whose drive it works on: its own, or the one of an older session.</summary>
    public Guid Storage { get; }

    /// <summary>The MCP servers that were chosen for it. Null for all.</summary>
    public Guid[]? Servers { get; }

    /// <summary>The own login the last runner was started with. Null for the one of the installation.</summary>
    public Guid? Login { get; set; }

    public string? Name { get; set; }

    /// <summary>By a person. The agent's names don't count any more.</summary>
    public bool IsNameChosen { get; set; }

    /// <summary>A pod has run before.</summary>
    public bool HasStarted { get; set; }

    public Restart? Restart { get; set; }
    public string? Model { get; set; }
    public string? Effort { get; set; }
    public bool Awake
    {
        get;
        set
        {
            if (value && !field)
                WokenAt = DateTimeOffset.UtcNow;
            field = value;
        }
    }

    /// <summary>Null when a runner has started since then.</summary>
    public DateTimeOffset? WokenAt { get; set; }

    public long LastSeq { get; private set; }
    public int LastTurn { get; set; }
    public int? OpenTurn { get; set; }
    public DateTimeOffset? TurnSince { get; private set; }
    public TurnEnd? LastEnd { get; private set; }
    public string? LastLine { get; set; }
    public List<string> OpenAskings { get; }
    public Guid? RunnerStart { get; set; }
    public long RunnerBatch { get; set; }
    public string? RunnerUrl { get; set; }
    public PodState PodState { get; set; }
    public PodProblem? PodProblem { get; set; }
    public string? PodDetail { get; set; }
    public DateTimeOffset? MemoryOutAt { get; set; }

    /// <summary>Moves the last activity to now.</summary>
    public bool Active { get; set; }

    /// <param name="owner">Null for the runner, which has shown the key of this session.</param>
    /// <returns>Null when there is no such session, or it belongs to somebody else.</returns>
    public static async Task<LockedSession?> OpenAsync(
        NpgsqlDataSource database, Guid id, Owner? owner, CancellationToken ct)
    {
        var connection = await database.OpenConnectionAsync(ct);
        try
        {
            var transaction = await connection.BeginTransactionAsync(ct);
            var found = await connection.QueryAsync(
                """
                select sessions.*, storages.size_gi as storage_size, storages.root as storage_root
                from sessions join storages on storages.id = storage
                where sessions.id = $1 and ($2::text is null or sessions.owner = $2 and sessions.deleted_at is null) for update of sessions
                """,
                [id, owner?.Id], row => new LockedSession(connection, transaction, row), ct);
            if (found is [var session])
                return session;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
        await connection.DisposeAsync();
        return null;
    }

    /// <summary>Size and sudo belong to the storage, so they are the same for all its sessions.</summary>
    /// <param name="row">With <c>storage_size</c> and <c>storage_root</c>.</param>
    public static Machine MachineOf(NpgsqlDataReader row) =>
        row.Json<Machine>("machine") with { DriveGi = row.Get<int>("storage_size"), Root = row.Get<bool>("storage_root") };

    public void Append(Entry entry, DateTimeOffset time)
    {
        _events.Add(new SessionEvent(++LastSeq, time, entry.Turn, entry.Type, entry.Data));
        var data = entry.Read();
        LastLine = OneLine.Of(data) ?? LastLine;
        if (data is TurnStarted)
            (TurnSince, LastEnd) = (time, null);
        else if (data is TurnEnded ended)
            (TurnSince, LastEnd) = (null, ended.Reason);
    }

    public void Append(int? turn, EventData data) => Append(new Entry(turn, data.Type, data.ToJson()), DateTimeOffset.UtcNow);

    public async Task SaveAsync(CancellationToken ct)
    {
        if (_events.Count > 0)
            await Connection.ExecuteAsync(
                """
                insert into events (session, seq, time, turn, type, data)
                select $1, seq, time, turn, type, data::json
                from unnest($2::bigint[], $3::timestamptz[], $4::int[], $5::text[], $6::text[]) as e (seq, time, turn, type, data)
                """,
                [
                    Id, _events.Select(e => e.Seq).ToArray(), _events.Select(e => e.Time.ToUniversalTime()).ToArray(),
                    _events.Select(e => e.Turn).ToArray(), _events.Select(e => e.Type).ToArray(),
                    _events.Select(e => e.Data.GetRawText()).ToArray()
                ], ct);

        await Connection.ExecuteAsync(
            """
            update sessions set name = $2, model = $3, effort = $4, awake = $5, last_seq = $6, last_turn = $7, open_turn = $8,
                open_askings = $9, runner_start = $10, runner_batch = $11,
                last_activity = case when $12 then now() else last_activity end, machine = $13::json, runner_url = $14,
                pod_state = $15, pod_problem = $16, pod_detail = $17, memory_out_at = $18,
                turn_since = $19, last_end = $20, last_line = $21,
                name_chosen = $22, has_started = $23, restart = $24, woken_at = $25, login = $26
            where id = $1
            """,
            [
                Id, Name, Model, Effort, Awake, LastSeq, LastTurn, OpenTurn, OpenAskings.ToArray(), RunnerStart, RunnerBatch,
                Active, Sql.ToJson(Machine), RunnerUrl, $"{PodState}", PodProblem?.ToString(), PodDetail, MemoryOutAt,
                TurnSince?.ToUniversalTime(), LastEnd?.ToString(), LastLine,
                IsNameChosen, HasStarted, Restart?.ToString(), WokenAt?.ToUniversalTime(), Login
            ], ct);

        // Only says "look". Postgres sends it when the change is visible to others.
        await Connection.ExecuteAsync("select pg_notify('session', $1)", [Id.ToString()], ct);
        await _transaction.CommitAsync(ct);
        foreach (var end in _events.Select(e => e.Read()).OfType<TurnEnded>())
            Metrics.TurnEnded(Agent, end.Reason);
    }

    /// <summary>Without <see cref="SaveAsync"/> before, nothing has changed.</summary>
    public async ValueTask DisposeAsync()
    {
        await _transaction.DisposeAsync();
        await Connection.DisposeAsync();
    }
}
