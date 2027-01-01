using CloudAgent.Contracts;
using Npgsql;

namespace CloudAgent.Api;

/// <summary>What the runner reports, and what it gets to do. The runner has shown the key of the session.</summary>
internal sealed class RunnerStore(NpgsqlDataSource database, SettingsStore settings)
{
    /// <returns><see cref="Outcome.Conflict"/> when the pod is about to be deleted.</returns>
    public async Task<(Outcome, RunnerSession?)> StartAsync(Guid id, RunnerStart start, CancellationToken ct)
    {
        await using var session = await LockedSession.OpenAsync(database, id, owner: null, ct);
        if (session is null)
            return (Outcome.NotFound, null);
        if (!session.Awake || session.Restart == Restart.Now)
            return (Outcome.Conflict, null);

        // The same start again only means that our answer got lost.
        if (session.RunnerStart != start.StartId)
        {
            await session.InterruptAsync(ct);
            session.RunnerStart = start.StartId;
            session.RunnerBatch = 0;
            session.HasStarted = true;
            var waited = DateTimeOffset.UtcNow - session.WokenAt;
            session.WokenAt = null;
            // From now on the home directory holds programs for this processor.
            session.Machine = session.Machine with { Architecture = session.Machine.Architecture ?? start.Architecture };
            await session.SaveAsync(ct);
            if (waited is { } duration)
                Metrics.WokeUp(session.Agent, duration);
        }
        return (Outcome.Done, new RunnerSession(id, session.Agent, session.LastTurn, session.Machine,
            session.Model is { } model ? new ModelChoice(model, session.Effort) : null,
            await settings.ForRunnerAsync(session.Connection, session.Owner, session.Servers, ct)));
    }

    /// <returns><see cref="Outcome.Conflict"/> when another start of the runner has taken over.</returns>
    public async Task<(Outcome, BatchResult?)> AddBatchAsync(Guid id, RunnerBatch batch, CancellationToken ct)
    {
        await using var session = await LockedSession.OpenAsync(database, id, owner: null, ct);
        if (session is null)
            return (Outcome.NotFound, null);
        if (session.RunnerStart != batch.StartId)
            return (Outcome.Conflict, null);

        var refused = new List<Guid>();
        if (batch.Number <= session.RunnerBatch)
        {
            // Known already, only our answer got lost. Say the same again.
            foreach (var started in batch.Events.Select(e => e.Read()).OfType<TurnStarted>())
                if (await session.IsWithdrawnAsync(started.Prompt.Id, ct))
                    refused.Add(started.Prompt.Id);
            return (Outcome.Done, new BatchResult(refused));
        }

        foreach (var entry in batch.Events)
            if (!await TakeAsync(session, entry, ct))
                refused.Add(((TurnStarted)entry.Read()!).Prompt.Id);

        await session.Connection.ExecuteAsync(
            """
            insert into drafts (session, items) values ($1, $2::json)
            on conflict (session) do update set items = excluded.items
            """, [id, Sql.ToJson(batch.Draft)], ct);
        if (batch.Handled is { Count: > 0 } handled)
            await session.Connection.ExecuteAsync(
                "update inbox set state = 'done' where session = $1 and id = any($2) and state = 'waiting'",
                [id, handled.ToArray()], ct);
        if (batch.Events.Select(e => e.Read()).OfType<TurnEnded>().Any(e => e.Reason == TurnEnd.Interrupted))
            await session.RescueAnswersAsync(ct);

        session.LastLine = batch.Draft.Select(e => OneLine.Of(e.Read())).LastOrDefault(l => l is not null) ?? session.LastLine;
        session.RunnerBatch = batch.Number;
        session.Active = batch.Events.Count > 0 || batch.Draft.Count > 0;
        await session.SaveAsync(ct);
        return (Outcome.Done, new BatchResult(refused));
    }

    public async Task<Inbox> ReadInboxAsync(Guid id, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        return new Inbox(await connection.QueryAsync(
            "select id, item from inbox where session = $1 and state = 'waiting' order by id", [id],
            r => r.Json<InboxItem>("item") with { Id = r.Get<long>("id") }, ct));
    }

    /// <returns>False for a turn that must not run, because its prompt isn't waiting any more.</returns>
    private static async Task<bool> TakeAsync(LockedSession session, RunnerEvent entry, CancellationToken ct)
    {
        switch (entry.Read())
        {
            case TurnStarted started:
                var taken = await session.Connection.ExecuteAsync(
                    "update inbox set state = 'done' where session = $1 and prompt_id = $2 and state = 'waiting'",
                    [session.Id, started.Prompt.Id], ct);
                if (taken == 0)
                    return false;
                session.OpenTurn = entry.Turn;
                session.LastTurn = entry.Turn ?? session.LastTurn;
                break;

            case TurnEnded ended:
                // After an interruption a question can still be answered.
                if (ended.Reason != TurnEnd.Interrupted)
                    await session.DismissAskingsAsync(ct);
                await session.CloseTurnAsync(ct);
                break;

            case Asking { State: AskingState.Open } asking:
                if (!session.OpenAskings.Contains(asking.Id))
                    session.OpenAskings.Add(asking.Id);
                break;

            case Asking asking:
                // Answered in a browser already: that is in the log, with the answer.
                if (!session.OpenAskings.Remove(asking.Id))
                    return true;
                break;

            case SessionChanged change:
                session.Name = session.IsNameChosen ? session.Name : change.Title ?? session.Name;
                session.Model = change.Model ?? session.Model;
                session.Effort = change.Effort ?? session.Effort;
                break;

            case DriveUsed drive:
                await session.Connection.ExecuteAsync("update sessions set drive_used = $2 where id = $1", [session.Id, drive.Percent], ct);
                return true;

            case Account account:
                // What a new pod doesn't know yet must not wipe what another one has found out.
                await session.Connection.ExecuteAsync(
                    """
                    insert into logins (owner, agent, account, updated_at, limits_at)
                    values ($1, $2, jsonb_strip_nulls($3::jsonb), $4, case when $5 then $4 end)
                    on conflict (owner, agent) do update set
                        account = logins.account || case when $6 then excluded.account else excluded.account - 'login' end,
                        updated_at = excluded.updated_at,
                        limits_at = case when $5 and excluded.account->'limits' is distinct from logins.account->'limits'
                            then excluded.updated_at else logins.limits_at end
                    where logins.updated_at <= excluded.updated_at
                    """,
                    [
                        session.Owner, session.Agent, entry.Data.GetRawText(), entry.Time.ToUniversalTime(), account.Limits is not null,
                        account.Login != LoginState.Unknown
                    ], ct);
                return true;
        }

        session.Append(entry, entry.Time);
        return true;
    }
}
