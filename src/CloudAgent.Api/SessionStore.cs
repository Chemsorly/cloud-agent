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
        if (wanted is { SharedStorage: true, Storage: null } && !settings.CanShareStorage)
            return "This installation doesn't allow several sessions in a workspace at the same time.";
        await using var connection = await database.OpenConnectionAsync(ct);
        return await logins.IsMissingAsync(connection, owner.Id, wanted.Agent, ct) ? AgentLogins.Missing : null;
    }

    /// <returns>Without a session and without a text when the id is taken by somebody else.</returns>
    public async Task<(SessionInfo? Session, string? Problem)> CreateAsync(Owner owner, NewSession wanted, CancellationToken ct)
    {
        await using (var connection = await database.OpenConnectionAsync(ct))
        await using (var transaction = await connection.BeginTransactionAsync(ct))
        {
            var (storage, machine) = (wanted.Storage ?? wanted.Id, wanted.Machine ?? settings.DefaultMachine);
            if (wanted.Storage is null)
                await connection.ExecuteAsync(
                    "insert into storages (id, owner, size_gi, root, holder, shared) values ($1, $2, $3, $4, $1, $5) on conflict do nothing",
                    [storage, owner.Id, machine.DriveGi, machine.Root, wanted.SharedStorage == true], ct);
            // Also for a new one: the id could be the one of somebody else's files.
            var found = await connection.QueryAsync(
                "select size_gi, root from storages where id = $1 and owner = $2 and deleted_at is null for update", [storage, owner.Id],
                r => (SizeGi: r.Get<int>("size_gi"), Root: r.Get<bool>("root")), ct);
            if (found is not [var there])
                return (null, wanted.Storage is null ? null : "This workspace is not there any more.");
            var before = machine with { DriveGi = there.SizeGi, Root = there.Root };
            if (wanted.Machine is null)
                machine = before;
            if (machine.ProblemAfter(before, hasStarted: false) is { } problem)
                return (null, problem);

            await connection.ExecuteAsync(
                """
                insert into sessions (id, owner, agent, model, effort, machine, awake, name, servers, storage)
                values ($1, $2, $3, $4, $5, $6::json, true, $7, $8, $9)
                on conflict do nothing
                """,
                [
                    wanted.Id, owner.Id, wanted.Agent, wanted.Model?.Model, wanted.Model?.Effort,
                    Sql.ToJson(machine), OneLine.Of(wanted.Prompt.Text) ?? wanted.Prompt.Files?[0].Name,
                    wanted.Servers?.ToArray(), storage
                ], ct);
            // Somebody else's, or not this one sent again.
            if (await connection.QueryAsync("select id from sessions where id = $1 and owner = $2 and storage = $3", [wanted.Id, owner.Id, storage],
                    r => r.GetGuid(0), ct) is [])
                return (null, null);
            await ChangeStorageAsync(connection, storage, machine, ct);
            await transaction.CommitAsync(ct);
        }

        // If this fails, the browser sends the same again and both steps are repeated without harm.
        if (await AddPromptAsync(owner, wanted.Id, wanted.Prompt, ct) != Outcome.Done)
            return (null, null);

        await using var reading = await database.OpenConnectionAsync(ct);
        return ((await ReadAsync(reading, "id = $1", [wanted.Id], ct)).Single(), null);
    }

    /// <summary>It only ever gets larger, and sudo stays.</summary>
    private static Task ChangeStorageAsync(NpgsqlConnection connection, Guid storage, Machine machine, CancellationToken ct) =>
        connection.ExecuteAsync("update storages set size_gi = greatest(size_gi, $2), root = root or $3 where id = $1",
            [storage, machine.DriveGi, machine.Root], ct);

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
        await ChangeStorageAsync(session.Connection, session.Storage, machine, ct);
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
    /// It is gone for people at once. The Controller removes the pod, and after that <see cref="ControllerStore"/> the rest.
    /// </summary>
    /// <param name="withFiles">Otherwise they stay as a storage, and always when another session works with them.</param>
    public async Task<Outcome> DeleteAsync(Owner owner, Guid id, bool withFiles, CancellationToken ct)
    {
        await using var session = await LockedSession.OpenAsync(database, id, owner, ct);
        if (session is null)
            return Outcome.NotFound;
        await session.Connection.ExecuteAsync("update sessions set deleted_at = now() where id = $1", [id], ct);
        session.Awake = false;
        session.RunnerStart = null;
        // First the lock, then the look: the last two sessions of a storage may be deleted at the same moment.
        await session.Connection.ExecuteAsync("select from storages where id = $1 for update", [session.Storage], ct);
        await session.Connection.ExecuteAsync(
            """
            update storages set name = coalesce(name, $2), deleted_at = case
                when $3 and not exists (select from sessions where storage = $1 and deleted_at is null) then now() else deleted_at end
            where id = $1
            """, [session.Storage, session.Name, withFiles], ct);
        await session.SaveAsync(ct);
        return Outcome.Done;
    }

    public async Task<Offer> OfferAsync(Owner owner, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        return new Offer(await logins.ForBrowserAsync(connection, owner, ct), settings.DefaultMachine, settings.Limit,
            settings.CanShareStorage ? true : null);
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
         from (select sessions.*, storages.size_gi as storage_size, storages.root as storage_root, storages.used, storages.holder, storages.shared
               from sessions join storages on storages.id = storage) as sessions
         where {condition}
         """, values, InfoOf, ct);

    private SessionInfo InfoOf(NpgsqlDataReader row) => new(
        row.Get<Guid>("id"), row.Get<string>("agent")!, State(row), row.Get<DateTimeOffset>("last_activity"),
        row.Get<long>("last_seq"), row.Get<long>("seen_seq"), LockedSession.MachineOf(row), row.Get<string>("name"),
        row.Get<string>("model") is { } model ? new ModelChoice(model, row.Get<string>("effort")) : null,
        AwakeUntil(row),
        row.Get<string>("waiting") is null ? null : [.. row.Json<InboxItem[]>("waiting").Select(i => i.Prompt!)],
        row.Get<bool>("awake") && row.Get<string>("pod_problem") is { } problem ? Enum.Parse<PodProblem>(problem) : null,
        row.Get<bool>("awake") ? row.Get<string>("pod_detail") : null, row.Get<string>("last_line"),
        row.Get<string>("last_end") is { } end ? Enum.Parse<TurnEnd>(end) : null, row.Get<DateTimeOffset?>("turn_since"),
        row.Get<DateTimeOffset?>("seen_at"), row.Get<bool>("has_started") ? true : null, row.Get<int?>("used"),
        row.Get<string[]>("open_askings") is { Length: > 0 } ? true : null, row.Get<Guid[]>("servers"),
        row.Get<bool>("awake") && row.Get<Guid?>("runner_start") is not null ? logins.SourceOf(row.Get<string>("agent")!, row.Get<Guid?>("login")) : null,
        row.Get<Guid>("storage"), WaitsFor(row));

    private static Guid? WaitsFor(NpgsqlDataReader row) =>
        !row.Get<bool>("shared") && State(row) is SessionState.Starting or SessionState.CantStart && row.Get<Guid>("holder") != row.Get<Guid>("id")
            ? row.Get<Guid>("holder")
            : null;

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
