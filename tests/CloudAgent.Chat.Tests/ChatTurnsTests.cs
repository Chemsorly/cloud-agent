using CloudAgent.Contracts;

namespace CloudAgent.Chat.Tests;

public sealed class ChatTurnsTests
{
    private readonly ChatLog _log = new();
    private readonly ChatTurns _turns = new();
    private long _seq;

    private IReadOnlyList<ChatTurn> Add(int turn, params EventData[] events)
    {
        _log.Add(events.Select(e => new SessionEvent(++_seq, DateTimeOffset.UnixEpoch.AddSeconds(_seq), turn, e.Type, e.ToJson())), null);
        return _turns.From(_log.Items);
    }

    private static TurnStarted Prompt() => new(new Prompt(Guid.NewGuid(), "Do it"));
    private static ToolCall Call(string id, ToolKind kind = ToolKind.Command, string? parent = null) =>
        new(id, kind, "Tool", id, ToolState.Done, ParentId: parent);

    private static string Shape(IEnumerable<TurnPart> parts) => string.Join(' ', parts.Select(p => p switch
    {
        StepsPart steps => $"steps:{steps.Steps.Count}", TextPart => "text", _ => "asking"
    }));

    [Fact]
    public void Finished_work_folds_and_the_result_stays()
    {
        Add(1, Prompt(), new AgentText("a", "First"), Call("1"), Call("2"), new AgentText("b", "Then"), Call("3"), Call("4"), new AgentText("c", "Result"));
        var turn = _turns.From(_log.Items).Single();
        Assert.Equal(("", "text steps:2 text steps:2 text"), (Shape(turn.Work), Shape(turn.Parts)));

        turn = Add(1, new TurnEnded(TurnEnd.Done)).Single();
        Assert.Equal(("text steps:2 text steps:2", "text"), (Shape(turn.Work), Shape(turn.Parts)));
        Assert.Equal("4 steps: 4 commands", Words.Of(turn.Work));
    }

    [Fact]
    public void Little_work_doesnt_fold_and_trouble_folds_later()
    {
        Assert.Empty(Add(1, Prompt(), Call("1"), new TurnEnded(TurnEnd.Done))[0].Work);
        Assert.Empty(Add(2, Prompt(), Call("2"), Call("3"), Call("4"), Call("5"), new TurnEnded(TurnEnd.OutOfMemory))[1].Work);
        Assert.Equal("steps:4", Shape(Add(3, Prompt())[1].Work));
    }

    [Fact]
    public void Work_after_the_end_leaves_the_result_where_it_is()
    {
        Add(1, Prompt(), Call("1"), Call("2"), Call("3"), Call("4"), new AgentText("a", "Result"), new TurnEnded(TurnEnd.Done));
        // Without the number of a turn.
        _log.Add(new EventData[] { Call("5"), new AgentText("b", "The background command is done") }
            .Select(e => new SessionEvent(++_seq, DateTimeOffset.UnixEpoch.AddSeconds(_seq), null, e.Type, e.ToJson())), null);
        var turn = _turns.From(_log.Items).Single();
        Assert.Equal(("steps:4", "text steps:1 text"), (Shape(turn.Work), Shape(turn.Parts)));
    }

    [Fact]
    public void Steps_of_a_subagent_are_inside_of_it()
    {
        var turn = Add(1, Prompt(), Call("s", ToolKind.Subagent), Call("a", parent: "s"), Call("b", parent: "s"), Call("lost", parent: "unknown"))[0];
        var steps = Assert.IsType<StepsPart>(Assert.Single(turn.Parts)).Steps;
        Assert.Equal(["s", "lost"], steps.Select(s => ((ToolCall)s.Item.Data).Id));
        Assert.Equal(2, steps[0].Steps.Count);
    }

    [Fact]
    public void Turns_without_news_stay_the_same()
    {
        Add(1, Prompt(), new TurnEnded(TurnEnd.Done));
        var before = Add(2, Prompt());
        var after = Add(2, new AgentText("a", "New"));
        Assert.Same(before[0], after[0]);
        Assert.NotSame(before[1], after[1]);
    }

    [Fact]
    public void Older_entries_come_before_and_complete_what_was_cut_off()
    {
        SessionEvent Event(long seq, int turn, EventData data) => new(seq, DateTimeOffset.UnixEpoch.AddSeconds(seq), turn, data.Type, data.ToJson());
        SessionEvent[] all =
        [
            Event(1, 1, Prompt()), Event(2, 1, new TurnEnded(TurnEnd.Done)), Event(3, 2, Prompt()),
            Event(4, 2, Call("x") with { State = ToolState.Running }), Event(5, 2, Call("x"))
        ];
        _log.Add(all[4..], null);
        Assert.True(_log.HasOlder);
        Assert.Null(_turns.From(_log.Items).Single().Prompt);

        _log.AddOlder(all[..4]);
        Assert.False(_log.HasOlder);
        Assert.Equal([true, true], _turns.From(_log.Items).Select(t => t.Prompt is not null));
        Assert.Equal(TimeSpan.FromSeconds(1), _log.Items[^1].Until - _log.Items[^1].Since);
    }

    [Fact]
    public void A_diff_finds_what_is_the_same()
    {
        var diff = LineDiff.Of("a\nb\nc\nd", "a\nc\nx\nd", 10);
        Assert.Equal(["=10a", "-11b", "=11c", "+12x", "=13d"], diff.Select(l =>
            $"{l.Change switch { LineChange.Added => "+", LineChange.Removed => "-", _ => "=" }}{l.Number}{l.Text}"));
        Assert.All(LineDiff.Of(null, "a\nb\n", null), l => Assert.Equal((LineChange.Added, null), (l.Change, l.Number)));
    }
}
