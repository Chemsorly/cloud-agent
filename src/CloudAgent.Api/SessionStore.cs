using CloudAgent.Contracts;
using Npgsql;

namespace CloudAgent.Api;

internal enum Outcome { Done, NotFound, Conflict }

/// <summary>What browsers do with sessions. Every call takes the owner, and a session of somebody else doesn't exist.</summary>
internal sealed class SessionStore(NpgsqlDataSource database, ApiSettings settings, RunnerCaller runners)
{
    public async Task<IReadOnlyList<SessionInfo>> ListAsync(Owner owner, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        return await ReadAsync(connection, "owner = $1 order by last_activity desc", [owner.Id], ct);
    }

    /// <returns>Null when the id is taken by somebody else.</returns>
    public async Task<SessionInfo?> CreateAsync(Owner owner, NewSession wanted, CancellationToken ct)
    {
        await using (var connection = await database.OpenConnectionAsync(ct))
            await connection.ExecuteAsync(
                """
                insert into sessions (id, owner, agent, model, effort, machine, awake, name) values ($1, $2, $3, $4, $5, $6::json, true, $7)
                on conflict do nothing
                """,
                [
                    wanted.Id, owner.Id, wanted.Agent, wanted.Model?.Model, wanted.Model?.Effort,
                    Sql.ToJson(wanted.Machine ?? settings.DefaultMachine), OneLine.Of(wanted.Prompt.Text)
                ], ct);

        // If this fails, the browser sends the same again and both steps are repeated without harm.
        if (await AddPromptAsync(owner, wanted.Id, wanted.Prompt, ct) != Outcome.Done)
            return null;

        await using var reading = await database.OpenConnectionAsync(ct);
        return (await ReadAsync(reading, "id = $1", [wanted.Id], ct)).Single();
    }

    public async Task<Outcome> AddPromptAsync(Owner owner, Guid id, Prompt prompt, CancellationToken ct)
    {
        await using var session = await LockedSession.OpenAsync(database, id, owner, ct);
        if (session is null)
            return Outcome.NotFound;

        var added = await session.Connection.ExecuteAsync(
            "insert into inbox (session, kind, prompt_id, item) values ($1, $2, $3, $4::json) on conflict do nothing",
            [id, nameof(InboxKind.Prompt), prompt.Id, Sql.ToJson(new InboxItem(0, InboxKind.Prompt, Prompt: prompt))], ct);
        if (added == 0)
            return Outcome.Done;

        session.Awake = true;
        session.Active = true;
        await session.SaveAsync(ct);
        _ = runners.LookAsync(id);
        return Outcome.Done;
    }

    public async Task<Outcome> WithdrawPromptAsync(Owner owner, Guid id, Guid prompt, CancellationToken ct)
    {
        await using var session = await LockedSession.OpenAsync(database, id, owner, ct);
        if (session is null)
            return Outcome.NotFound;

        var states = await session.Connection.QueryAsync(
            """
            with was as (select id, state from inbox where session = $1 and prompt_id = $2),
                 change as (update inbox set state = 'withdrawn' from was where inbox.id = was.id and was.state = 'waiting')
            select state from was
            """, [id, prompt], r => r.GetString(0), ct);
        if (states is not [var state])
            return Outcome.NotFound;
        if (state == "done")
            return Outcome.Conflict;

        await session.SaveAsync(ct);
        return Outcome.Done;
    }

    /// <summary>The first answer counts. It is shown on all devices at once, before the agent has it.</summary>
    public async Task<Outcome> AnswerAsync(Owner owner, Guid id, Answer answer, CancellationToken ct)
    {
        await using var session = await LockedSession.OpenAsync(database, id, owner, ct);
        if (session is null)
            return Outcome.NotFound;

        var asked = await session.FindAskingAsync(answer.AskingId, ct);
        if (asked is not var (turn, asking))
            return Outcome.NotFound;
        if (!session.OpenAskings.Remove(answer.AskingId))
            return Outcome.Conflict;

        session.Append(turn, asking with
        {
            State = answer.Fields is null ? AskingState.Dismissed : AskingState.Answered, Answers = answer.Fields
        });
        if (turn is not null && turn == session.OpenTurn)
            await AddToInboxAsync(session, new InboxItem(0, InboxKind.Answer, Answer: answer), ct);
        else
            await session.AddAnswerAsPromptAsync(asking, answer, ct);
        session.Active = true;
        await session.SaveAsync(ct);
        _ = runners.LookAsync(id);
        return Outcome.Done;
    }

    /// <summary>Only ever moves forward: two devices may tell in any order.</summary>
    public async Task<Outcome> MarkSeenAsync(Owner owner, Guid id, long seq, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        var known = await connection.QueryAsync(
            """
            with change as (
                update sessions set seen_seq = least($3, last_seq), seen_at = now() where id = $1 and owner = $2 and seen_seq < least($3, last_seq)
                returning id)
            select (select pg_notify('session', id::text) from change)::text, id from sessions where id = $1 and owner = $2
            """, [id, owner.Id, seq], r => r.Get<Guid>("id"), ct);
        return known is [] ? Outcome.NotFound : Outcome.Done;
    }

    public async Task<Outcome> StopAsync(Owner owner, Guid id, CancellationToken ct)
    {
        await using var session = await LockedSession.OpenAsync(database, id, owner, ct);
        if (session is null)
            return Outcome.NotFound;
        if (session.OpenTurn is not { } turn)
            return Outcome.Done;

        await AddToInboxAsync(session, new InboxItem(0, InboxKind.Stop, Turn: turn), ct);
        await session.SaveAsync(ct);
        _ = runners.LookAsync(id);
        return Outcome.Done;
    }

    public async Task<Outcome> ChooseModelAsync(Owner owner, Guid id, ModelChoice model, CancellationToken ct)
    {
        await using var session = await LockedSession.OpenAsync(database, id, owner, ct);
        if (session is null)
            return Outcome.NotFound;

        session.Model = model.Model;
        session.Effort = model.Effort;
        await AddToInboxAsync(session, new InboxItem(0, InboxKind.Model, Model: model), ct);
        await session.SaveAsync(ct);
        _ = runners.LookAsync(id);
        return Outcome.Done;
    }

    private static Task AddToInboxAsync(LockedSession session, InboxItem item, CancellationToken ct) =>
        session.Connection.ExecuteAsync("insert into inbox (session, kind, item) values ($1, $2, $3::json)",
            [session.Id, item.Kind.ToString(), Sql.ToJson(item)], ct);

    internal Task<List<SessionInfo>> ReadAsync(
        NpgsqlConnection connection, string condition, object?[] values, CancellationToken ct) => connection.QueryAsync(
        $"""
         select *, (select json_agg(item order by id) from inbox
                    where session = sessions.id and state = 'waiting' and kind = 'Prompt') as waiting
         from sessions where {condition}
         """, values, row => new SessionInfo(
            row.Get<Guid>("id"), row.Get<string>("agent")!, State(row), row.Get<DateTimeOffset>("last_activity"),
            row.Get<long>("last_seq"), row.Get<long>("seen_seq"), row.Json<Machine>("machine"), row.Get<string>("name"),
            row.Get<string>("model") is { } model ? new ModelChoice(model, row.Get<string>("effort")) : null,
            AwakeUntil(row),
            row.Get<string>("waiting") is null ? null : [.. row.Json<InboxItem[]>("waiting").Select(i => i.Prompt!)],
            row.Get<bool>("awake") && row.Get<string>("pod_problem") is { } problem ? Enum.Parse<PodProblem>(problem) : null,
            row.Get<bool>("awake") ? row.Get<string>("pod_detail") : null, row.Get<string>("last_line"),
            row.Get<string>("last_end") is { } end ? Enum.Parse<TurnEnd>(end) : null, row.Get<DateTimeOffset?>("turn_since"),
            row.Get<DateTimeOffset?>("seen_at")), ct);

    private DateTimeOffset? AwakeUntil(NpgsqlDataReader row) => State(row) is SessionState.Ready or SessionState.WaitingForYou
        ? row.Get<DateTimeOffset>("last_activity") + settings.IdleTime
        : null;

    private static SessionState State(NpgsqlDataReader row) =>
        !row.Get<bool>("awake") ? SessionState.Asleep
        : row.Get<string>("pod_state") == nameof(PodState.CantStart) ? SessionState.CantStart
        : row.Get<Guid?>("runner_start") is null ? SessionState.Starting
        : row.Get<string[]>("open_askings") is { Length: > 0 } ? SessionState.WaitingForYou
        : row.Get<int?>("open_turn") is not null ? SessionState.Working
        : SessionState.Ready;
}
