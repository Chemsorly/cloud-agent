using CloudAgent.Contracts;

namespace CloudAgent.Chat;

/// <summary>For the line that shows where somebody stopped reading.</summary>
/// <param name="Seq">The last entry that was seen.</param>
public sealed record NewSince(long Seq, DateTimeOffset Time);

/// <summary>A prompt and everything the agent did about it.</summary>
/// <param name="Work">What is folded into one line, because the turn is over and the result matters more.</param>
/// <param name="Parts">What is shown.</param>
/// <param name="End">Null while the turn runs, or when the end is not known yet.</param>
public sealed record ChatTurn(
    string Key, ChatItem? Prompt, IReadOnlyList<TurnPart> Work, IReadOnlyList<TurnPart> Parts, ChatItem? End,
    long LastSeq)
{
    /// <summary>The pod went while the agent waited for an answer. Nothing was cut off, and the answer can still be given.</summary>
    public bool HasOnlyWaited => End?.Data is TurnEnded { Reason: TurnEnd.Interrupted } && Work.Concat(Parts).LastOrDefault() is AskingPart;
}

/// <summary>Neighbours of the same kind. Steps in a row share one box.</summary>
public abstract record TurnPart(string Key);

public sealed record TextPart(ChatItem Item) : TurnPart(Item.Key);

public sealed record AskingPart(ChatItem Item) : TurnPart(Item.Key);

public sealed record StepsPart(IReadOnlyList<ChatStep> Steps) : TurnPart(Steps[0].Item.Key);

/// <param name="Item">A tool call, a thought, or a message this version doesn't know.</param>
/// <param name="Steps">What a subagent did.</param>
public sealed record ChatStep(ChatItem Item, IReadOnlyList<ChatStep> Steps);

/// <summary>Sorts the items of a log into turns. Turns without news stay the same objects, so nothing is drawn again.</summary>
public sealed class ChatTurns
{
    /// <summary>Fewer steps are easier to read than a line about them.</summary>
    private const int WorthFolding = 4;

    private Dictionary<string, (ChatItem[] Items, bool IsLast, ChatTurn Turn)> _known = [];

    public IReadOnlyList<ChatTurn> From(IReadOnlyList<ChatItem> items)
    {
        var groups = new List<List<ChatItem>>();
        foreach (var item in items)
        {
            // What an agent says after the end of a turn has no number. It belongs to the turn before.
            if (groups is not [.., var current] || (item.Turn is not null && item.Turn != current[0].Turn))
                groups.Add([item]);
            else
                current.Add(item);
        }

        var turns = new List<ChatTurn>();
        var known = new Dictionary<string, (ChatItem[], bool, ChatTurn)>();
        foreach (var group in groups)
        {
            var key = $"turn {group[0].Turn}";
            var isLast = group == groups[^1];
            var turn = _known.TryGetValue(key, out var before) && before.IsLast == isLast
                && before.Items.SequenceEqual(group, ReferenceEqualityComparer.Instance)
                    ? before.Turn
                    : Build(key, group, isLast);
            known[key] = ([.. group], isLast, turn);
            turns.Add(turn);
        }
        _known = known;
        return turns;
    }

    private static ChatTurn Build(string key, List<ChatItem> items, bool isLast)
    {
        var children = items.Where(i => i.Data is ToolCall { ParentId: not null }).ToLookup(i => ((ToolCall)i.Data).ParentId!);
        var ids = items.Select(i => i.Data).OfType<ToolCall>().Select(c => c.Id).ToHashSet();
        ChatStep StepOf(ChatItem item) =>
            new(item, item.Data is ToolCall call ? [.. children[call.Id].Select(StepOf)] : []);

        var parts = new List<TurnPart>();
        var steps = new List<ChatStep>();
        int? atEnd = null;
        void EndSteps()
        {
            if (steps.Count > 0)
                parts.Add(new StepsPart([.. steps]));
            steps.Clear();
        }

        foreach (var item in items)
            switch (item.Data)
            {
                case TurnStarted:
                    break;
                case TurnEnded:
                    EndSteps();
                    atEnd ??= parts.Count;
                    break;
                case ToolCall { ParentId: { } parent } when ids.Contains(parent):
                    break;
                case AgentText:
                    EndSteps();
                    parts.Add(new TextPart(item));
                    break;
                case Asking:
                    EndSteps();
                    parts.Add(new AskingPart(item));
                    break;
                default:
                    steps.Add(StepOf(item));
                    break;
            }
        EndSteps();

        var end = items.LastOrDefault(i => i.Data is TurnEnded);
        // After a turn that went wrong, the last steps say most. They fold when something new has begun.
        var isOver = end is not null && (!isLast || end.Data is TurnEnded { Reason: TurnEnd.Done });
        // What comes later, for example from a command in the background, must not take the result with it.
        var work = parts[..(atEnd ?? parts.Count)];
        var last = work.FindLastIndex(p => p is StepsPart);
        var isWorth = work.OfType<StepsPart>().Sum(p => p.Steps.Count) >= WorthFolding;
        var fold = isOver && isWorth ? last + 1 : 0;
        return new ChatTurn(key, items.FirstOrDefault(i => i.Data is TurnStarted), parts[..fold], parts[fold..], end,
            items.Max(i => i.Seq));
    }
}
