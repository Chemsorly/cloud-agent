using CloudAgent.Contracts;
using Npgsql;

namespace CloudAgent.Api;

internal enum Outcome
{
    Done,
    NotFound,
    Conflict,
    /// <summary>The session would have to wake up, and there is no login for its agent.</summary>
    NoLogin
}

/// <summary>What browsers do with sessions. Every call takes the owner, and a session of somebody else doesn't exist.</summary>
internal sealed class SessionStore(NpgsqlDataSource database, ApiSettings settings, RunnerCaller runners, AgentLogins logins)
{
    public async Task<IReadOnlyList<SessionInfo>> ListAsync(Owner owner, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        return await ReadAsync(connection, "owner = $1 and deleted_at is null order by last_activity desc", [owner.Id], ct);
    }

    /// <returns>A text when it isn't possible.</returns>
    public async Task<string?> ProblemWithAsync(Owner owner, NewSession wanted, CancellationToken ct)
    {
        if (!settings.Agents.Contains(wanted.Agent))
            return "This agent is not available.";
        if (wanted.Machine?.ProblemWithin(settings.Limit) is { } problem)
            return problem;
        await using var connection = await database.OpenConnectionAsync(ct);
        return await logins.IsMissingAsync(connection, owner.Id, wanted.Agent, ct) ? AgentLogins.Missing : null;
    }

    /// <returns>Null when the id is taken by somebody else.</returns>
    public async Task<SessionInfo?> CreateAsync(Owner owner, NewSession wanted, CancellationToken ct)
    {
        await using (var connection = await database.OpenConnectionAsync(ct))
            await connection.ExecuteAsync(
                """
                insert into sessions (id, owner, agent, model, effort, machine, awake, name, servers)
                values ($1, $2, $3, $4, $5, $6::json, true, $7, $8)
                on conflict do nothing
                """,
                [
                    wanted.Id, owner.Id, wanted.Agent, wanted.Model?.Model, wanted.Model?.Effort,
                    Sql.ToJson(wanted.Machine ?? settings.DefaultMachine), OneLine.Of(wanted.Prompt.Text) ?? wanted.Prompt.Files?[0].Name,
                    wanted.Servers?.ToArray()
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
        if (await CanNotWakeAsync(session, ct))
            return Outcome.NoLogin;

        var added = await session.Connection.ExecuteAsync(
            "insert into inbox (session, kind, prompt_id, item) values ($1, $2, $3, $4::json) on conflict do nothing",
            [id, nameof(InboxKind.Prompt), prompt.Id, Sql.ToJson(new InboxItem(0, InboxKind.Prompt, Prompt: prompt))], ct);
        if (added == 0)
            return Outcome.Done;

        if (prompt.Files is { Count: > 0 } files)
            await session.Connection.ExecuteAsync("update files set session = $1 where id = any($2) and owner = $3 and session is null",
                [id, files.Select(f => f.Id).ToArray(), owner.Id], ct);
        session.Awake = true;
        session.Active = true;
        await session.SaveAsync(ct);
        _ = runners.LookAsync(id);
        return Outcome.Done;
    }

    public async Task<Outcome> WakeAsync(Owner owner, Guid id, CancellationToken ct)
    {
        await using var session = await LockedSession.OpenAsync(database, id, owner, ct);
        if (session is null)
            return Outcome.NotFound;
        if (await CanNotWakeAsync(session, ct))
            return Outcome.NoLogin;
        session.Awake = true;
        session.Active = true;
        await session.SaveAsync(ct);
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
        if (answer.Fields is not null && await CanNotWakeAsync(session, ct))
            return Outcome.NoLogin;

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
            select (select pg_notify('session', id::text) from change)::text, id from sessions where id = $1 and owner = $2 and deleted_at is null
            """, [id, owner.Id, seq], r => r.Get<Guid>("id"), ct);
        return known is [] ? Outcome.NotFound : Outcome.Done;
    }

    /// <summary>Null, or empty: the agent may choose again.</summary>
    public async Task<Outcome> RenameAsync(Owner owner, Guid id, string? name, CancellationToken ct)
    {
        await using var session = await LockedSession.OpenAsync(database, id, owner, ct);
        if (session is null)
            return Outcome.NotFound;
        session.IsNameChosen = OneLine.Of(name ?? "") is not null;
        session.Name = OneLine.Of(name ?? "") ?? session.Name;
        await session.SaveAsync(ct);
        return Outcome.Done;
    }

    /// <summary>A pod that runs is replaced, but never in the middle of a turn.</summary>
    /// <returns>With a text when it isn't possible.</returns>
    public async Task<(Outcome, string? Problem)> ChangeMachineAsync(Owner owner, Guid id, Machine machine, CancellationToken ct)
    {
        await using var session = await LockedSession.OpenAsync(database, id, owner, ct);
        if (session is null)
            return (Outcome.NotFound, null);
        if ((machine.ProblemWithin(settings.Limit) ?? machine.ProblemAfter(session.Machine, session.HasStarted)) is { } problem)
            return (Outcome.Conflict, problem);
        if (session.Machine == machine)
            return (Outcome.Done, null);

        session.Machine = machine;
        if (session is { Awake: true, PodState: PodState.Starting or PodState.Ready })
        {
            session.Restart = session.OpenTurn is null ? Restart.Now : Restart.AfterTurn;
            if (session.Restart == Restart.Now)
                session.RunnerStart = null;
        }
        await session.SaveAsync(ct);
        return (Outcome.Done, null);
    }

    /// <summary>
    /// It is gone for people at once. The Controller removes pod and drive, and after that <see cref="ControllerStore"/> the rest.
    /// </summary>
    public async Task<Outcome> DeleteAsync(Owner owner, Guid id, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        var deleted = await connection.QueryAsync(
            """
            with change as (
                update sessions set deleted_at = now(), awake = false, runner_start = null
                where id = $1 and owner = $2 and deleted_at is null returning id)
            select id, pg_notify('session', id::text)::text from change
            """, [id, owner.Id], r => r.Get<Guid>("id"), ct);
        return deleted is [] ? Outcome.NotFound : Outcome.Done;
    }

    public async Task<Offer> OfferAsync(Owner owner, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        return new Offer(await logins.ForBrowserAsync(connection, owner, ct), settings.DefaultMachine, settings.Limit);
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

    /// <summary>Without a login its agent could do nothing. One that is awake has its login already.</summary>
    private async Task<bool> CanNotWakeAsync(LockedSession session, CancellationToken ct) =>
        !session.Awake && await logins.IsMissingAsync(session.Connection, session.Owner, session.Agent, ct);

    private static Task AddToInboxAsync(LockedSession session, InboxItem item, CancellationToken ct) =>
        session.Connection.ExecuteAsync("insert into inbox (session, kind, item) values ($1, $2, $3::json)",
            [session.Id, item.Kind.ToString(), Sql.ToJson(item)], ct);

    internal Task<List<SessionInfo>> ReadAsync(
        NpgsqlConnection connection, string condition, object?[] values, CancellationToken ct) => connection.QueryAsync(
        $"""
         select *, (select json_agg(item order by id) from inbox
                    where session = sessions.id and state = 'waiting' and kind = 'Prompt') as waiting
         from sessions where {condition}
         """, values, InfoOf, ct);

    private SessionInfo InfoOf(NpgsqlDataReader row) => new(
        row.Get<Guid>("id"), row.Get<string>("agent")!, State(row), row.Get<DateTimeOffset>("last_activity"),
        row.Get<long>("last_seq"), row.Get<long>("seen_seq"), row.Json<Machine>("machine"), row.Get<string>("name"),
        row.Get<string>("model") is { } model ? new ModelChoice(model, row.Get<string>("effort")) : null,
        AwakeUntil(row),
        row.Get<string>("waiting") is null ? null : [.. row.Json<InboxItem[]>("waiting").Select(i => i.Prompt!)],
        row.Get<bool>("awake") && row.Get<string>("pod_problem") is { } problem ? Enum.Parse<PodProblem>(problem) : null,
        row.Get<bool>("awake") ? row.Get<string>("pod_detail") : null, row.Get<string>("last_line"),
        row.Get<string>("last_end") is { } end ? Enum.Parse<TurnEnd>(end) : null, row.Get<DateTimeOffset?>("turn_since"),
        row.Get<DateTimeOffset?>("seen_at"), row.Get<bool>("has_started") ? true : null, row.Get<int?>("drive_used"),
        row.Get<string[]>("open_askings") is { Length: > 0 } ? true : null, row.Get<Guid[]>("servers"),
        row.Get<bool>("awake") && row.Get<Guid?>("runner_start") is not null ? logins.SourceOf(row.Get<string>("agent")!, row.Get<Guid?>("login")) : null);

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
