using CloudAgent.Contracts;

namespace CloudAgent.Api;

/// <summary>Beginning and end of turns, seen from the chat log.</summary>
internal static class SessionTurns
{
    /// <summary>The container starts again within seconds, but a report can take a little longer.</summary>
    private static readonly TimeSpan MemoryReportDelay = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The runner is gone in the middle of a turn. What was in progress goes into the log as far as it got. An open question
    /// stays open: it can still be answered.
    /// </summary>
    public static async Task InterruptAsync(this LockedSession session, CancellationToken ct)
    {
        if (session.OpenTurn is not { } turn)
            return;

        var draft = (await session.Connection.QueryAsync("select items from drafts where session = $1", [session.Id],
            r => r.Json<Entry[]>("items"), ct)).SelectMany(items => items).Select(item => item.Read()).ToList();
        var tools = await session.Connection.QueryAsync(
            "select type, data from events where session = $1 and turn = $2 and type = 'tool' order by seq", [session.Id, turn],
            r => (ToolCall)new Entry(turn, r.Get<string>("type")!, r.Json<System.Text.Json.JsonElement>("data")).Read()!, ct);

        foreach (var item in draft.Where(d => d is AgentText or AgentThought or TaskList))
            session.Append(turn, item!);
        // The last state of each call: the draft is newer than the log.
        foreach (var tool in tools.Concat(draft.OfType<ToolCall>()).GroupBy(t => t.Id).Select(calls => calls.Last()))
            if (tool.State == ToolState.Running)
                session.Append(turn, tool with { State = ToolState.Interrupted });

        session.Append(turn, new TurnEnded(
            session.MemoryOutAt > DateTimeOffset.UtcNow - MemoryReportDelay ? TurnEnd.OutOfMemory : TurnEnd.Interrupted));
        await session.Connection.ExecuteAsync("delete from drafts where session = $1", [session.Id], ct);
        await session.CloseTurnAsync(ct);
        await session.RescueAnswersAsync(ct);
    }

    /// <summary>Answers the runner didn't get any more. The next one doesn't know the question.</summary>
    public static async Task RescueAnswersAsync(this LockedSession session, CancellationToken ct)
    {
        foreach (var item in await session.Connection.QueryAsync(
                     "update inbox set state = 'done' where session = $1 and kind = 'Answer' and state = 'waiting' returning item",
                     [session.Id], r => r.Json<InboxItem>("item"), ct))
            if (await session.FindAskingAsync(item.Answer!.AskingId, ct) is var (_, asking))
                await session.AddAnswerAsPromptAsync(asking, item.Answer, ct);
    }

    /// <summary>
    /// The turn of a question is over, because its pod is gone. The answer then goes to the agent as a normal prompt: it still
    /// remembers what it asked.
    /// </summary>
    public static async Task AddAnswerAsPromptAsync(
        this LockedSession session, Asking asking, Answer answer, CancellationToken ct)
    {
        if (answer.Fields is not { } fields)
            return;
        var lines = fields.Select(f =>
        {
            var field = asking.Fields.FirstOrDefault(a => a.Id == f.FieldId);
            var picked = f.Values.Select(v => field?.Choices.FirstOrDefault(c => c.Value == v)?.Label ?? v).Append(f.Text)
                .Where(t => !string.IsNullOrWhiteSpace(t));
            return asking.Fields.Count > 1 ? $"{field?.Title}: {string.Join(", ", picked)}" : string.Join(", ", picked);
        });
        var prompt = new Prompt(Guid.NewGuid(), $"You asked: {asking.Text}\n\nMy answer: {string.Join('\n', lines)}");
        await session.Connection.ExecuteAsync(
            "insert into inbox (session, kind, prompt_id, item) values ($1, $2, $3, $4::json)",
            [session.Id, nameof(InboxKind.Prompt), prompt.Id, Sql.ToJson(new InboxItem(0, InboxKind.Prompt, Prompt: prompt))], ct);
        session.Awake = true;
        session.Active = true;
    }

    /// <summary>
    /// The new runner was faster than the news why the old one ended. An end of the same turn replaces the one before it.
    /// </summary>
    public static async Task ExplainInterruptionAsync(
        this LockedSession session, DateTimeOffset ranOutOfMemory, CancellationToken ct)
    {
        var ends = await session.Connection.QueryAsync(
            """
            select turn, data from events where session = $1 and type = 'turn.ended' and time >= $2 order by seq limit 1
            """, [session.Id, ranOutOfMemory.ToUniversalTime()], r => (Turn: r.Get<int?>("turn"), Data: r.Json<TurnEnded>("data")), ct);
        if (ends is [{ Data.Reason: TurnEnd.Interrupted } end])
            session.Append(end.Turn, new TurnEnded(TurnEnd.OutOfMemory));
    }

    /// <summary>A "stop") that is still waiting was meant for this turn, not for the next one.</summary>
    public static async Task CloseTurnAsync(this LockedSession session, CancellationToken ct)
    {
        session.OpenTurn = null;
        await session.Connection.ExecuteAsync(
            "update inbox set state = 'done' where session = $1 and kind = 'Stop' and state = 'waiting'", [session.Id], ct);
    }

    public static async Task DismissAskingsAsync(this LockedSession session, CancellationToken ct)
    {
        foreach (var id in session.OpenAskings)
            if (await session.FindAskingAsync(id, ct) is var (turn, asking))
                session.Append(turn, asking with { State = AskingState.Dismissed });
        session.OpenAskings.Clear();
    }

    public static async Task<(int? Turn, Asking Asking)?> FindAskingAsync(
        this LockedSession session, string id, CancellationToken ct)
    {
        var askings = await session.Connection.QueryAsync(
            "select turn, type, data from events where session = $1 and type in ('question', 'permission') order by seq desc",
            [session.Id],
            r => new Entry(r.Get<int?>("turn"), r.Get<string>("type")!, r.Json<System.Text.Json.JsonElement>("data")), ct);
        foreach (var entry in askings)
            if (entry.Read() is Asking asking && asking.Id == id)
                return (entry.Turn, asking);
        return null;
    }

    public static async Task<bool> IsWithdrawnAsync(this LockedSession session, Guid prompt, CancellationToken ct) =>
        (await session.Connection.QueryAsync(
            "select 1 from inbox where session = $1 and prompt_id = $2 and state = 'withdrawn'", [session.Id, prompt],
            _ => true, ct)).Count > 0;
}
