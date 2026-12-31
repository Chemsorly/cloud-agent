using CloudAgent.Contracts;

namespace CloudAgent.Api;

/// <summary>Beginning and end of turns, seen from the chat log.</summary>
internal static class SessionTurns
{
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

        foreach (var text in draft.Where(d => d is AgentText or AgentThought))
            session.Append(turn, text!);
        // The last state of each call: the draft is newer than the log.
        foreach (var tool in tools.Concat(draft.OfType<ToolCall>()).GroupBy(t => t.Id).Select(calls => calls.Last()))
            if (tool.State == ToolState.Running)
                session.Append(turn, tool with { State = ToolState.Interrupted });

        session.Append(turn, new TurnEnded(TurnEnd.Interrupted));
        await session.Connection.ExecuteAsync("delete from drafts where session = $1", [session.Id], ct);
        await session.CloseTurnAsync(ct);
    }

    /// <summary>A "stop" that is still waiting was meant for this turn, not for the next one.</summary>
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
