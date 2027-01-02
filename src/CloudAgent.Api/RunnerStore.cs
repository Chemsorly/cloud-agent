using CloudAgent.Contracts;
using Npgsql;

namespace CloudAgent.Api;

/// <summary>What the runner reports, and what it gets to do. The runner has shown the key of the session.</summary>
internal sealed class RunnerStore(NpgsqlDataSource database, SettingsStore settings, AgentLogins logins)
{
    /// <returns><see cref="Outcome.Conflict"/> when the pod is about to be deleted.</returns>
    public async Task<(Outcome, RunnerSession?)> StartAsync(Guid id, RunnerStart start, CancellationToken ct)
    {
        await using var session = await LockedSession.OpenAsync(database, id, owner: null, ct);
        if (session is null)
            return (Outcome.NotFound, null);
        if (!session.Awake || session.Restart == Restart.Now || !await CanUseStorageAsync(session, ct))
            return (Outcome.Conflict, null);

        var (own, login) = start.TakesLogin == true ? await logins.ForRunnerAsync(session.Connection, session.Owner, session.Agent, ct) : (null, null);
        session.Login = own;
        TimeSpan? waited = null;
        // The same start again only means that our answer got lost.
        if (session.RunnerStart != start.StartId)
        {
            await session.InterruptAsync(ct);
            session.RunnerStart = start.StartId;
            session.RunnerBatch = 0;
            session.HasStarted = true;
            waited = DateTimeOffset.UtcNow - session.WokenAt;
            session.WokenAt = null;
            // From now on the home directory holds programs for this processor.
            session.Machine = session.Machine with { Architecture = session.Machine.Architecture ?? start.Architecture };
        }
        await session.SaveAsync(ct);
        if (waited is { } duration)
            Metrics.WokeUp(session.Agent, duration);
        return (Outcome.Done, new RunnerSession(id, session.Agent, session.LastTurn, session.Machine,
            session.Model is { } model ? new ModelChoice(model, session.Effort) : null,
            await settings.ForRunnerAsync(session.Connection, session.Owner, session.Servers, ct), login));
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

    /// <summary>
    /// The last word on who works on a drive: a Controller that is just being replaced may create a pod that nobody has reported. The lock
    /// keeps <see cref="ControllerStore"/> from giving the storage to another session at this moment.
    /// </summary>
    private static async Task<bool> CanUseStorageAsync(LockedSession session, CancellationToken ct) =>
        (await session.Connection.QueryAsync("select shared or holder = $2 from storages where id = $1 for share", [session.Storage, session.Id],
            r => r.GetBoolean(0), ct)).Single();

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
                await session.Connection.ExecuteAsync("update storages set used = $2 where id = $1", [session.Storage, drive.Percent], ct);
                return true;

            case Account account:
                await AgentLogins.ReportAsync(session, entry, account, ct);
                return true;
        }

        session.Append(entry, entry.Time);
        return true;
    }
}
