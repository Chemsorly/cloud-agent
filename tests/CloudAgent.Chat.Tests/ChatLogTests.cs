using CloudAgent.Contracts;

namespace CloudAgent.Chat.Tests;

public sealed class ChatLogTests
{
    private static readonly DateTimeOffset Start = DateTimeOffset.UnixEpoch;
    private readonly ChatLog _log = new();

    private static SessionEvent Event(long seq, EventData data) => new(seq, Start.AddSeconds(seq), 1, data.Type, data.ToJson());
    private static Entry Draft(EventData data) => new(1, data.Type, data.ToJson());
    private static ToolCall Call(string id, ToolState state, string title = "") => new(id, ToolKind.Command, "Bash", title, state);

    [Fact]
    public void A_text_moves_from_the_draft_to_the_log_without_showing_twice()
    {
        _log.Add([], [Draft(new AgentText("m1", "Hel"))]);
        Assert.True(Assert.Single(_log.Items).IsDraft);

        _log.Add([Event(1, new AgentText("m1", "Hello"))], []);
        var item = Assert.Single(_log.Items);
        Assert.Equal((new AgentText("m1", "Hello"), false), (item.Data, item.IsDraft));
    }

    [Fact]
    public void A_step_keeps_its_place_and_its_beginning()
    {
        _log.Add([Event(1, Call("c1", ToolState.Running)), Event(2, new AgentText("m1", "Meanwhile"))], [Draft(Call("c1", ToolState.Running, "ls"))]);
        Assert.Equal("ls", ((ToolCall)_log.Items[0].Data).Title);
        Assert.Equal(Start.AddSeconds(1), _log.Items[0].Since);

        _log.Add([Event(3, Call("c1", ToolState.Done, "ls"))], []);
        Assert.Equal([Call("c1", ToolState.Done, "ls"), new AgentText("m1", "Meanwhile")], _log.Items.Select(i => i.Data));
        Assert.Equal(Start.AddSeconds(1), _log.Items[0].Since);
    }

    [Fact]
    public void What_was_there_already_is_not_added_again()
    {
        _log.Add([Event(1, new AgentText("m1", "a")), Event(2, new TurnEnded(TurnEnd.Done))], null);
        _log.Add([Event(1, new AgentText("m1", "a")), Event(2, new TurnEnded(TurnEnd.Done)), Event(3, new AgentText("m2", "b"))], null);

        Assert.Equal((3, 3), (_log.Items.Count, _log.LastSeq));
    }

    [Fact]
    public void A_reason_that_became_known_later_replaces_the_end_of_the_turn()
    {
        _log.Add([Event(1, new TurnEnded(TurnEnd.Interrupted)), Event(2, new TurnEnded(TurnEnd.OutOfMemory))], null);
        Assert.Equal(new TurnEnded(TurnEnd.OutOfMemory), Assert.Single(_log.Items).Data);
    }

    [Fact]
    public void An_unchanged_draft_stays()
    {
        _log.Add([], [Draft(new AgentText("m1", "Hel"))]);
        _log.Add([Event(1, new AgentThought("m0", "Hm"))], null);

        Assert.Equal([new AgentThought("m0", "Hm"), new AgentText("m1", "Hel")], _log.Items.Select(i => i.Data));
    }

    [Fact]
    public void The_use_of_the_context_is_kept_beside_the_conversation()
    {
        _log.Add([Event(1, new Usage(10, 100)), Event(2, new SessionChanged("Title"))], [Draft(new Usage(20, 100))]);

        Assert.Empty(_log.Items);
        Assert.Equal(20, _log.Usage!.ContextUsed);
    }

    [Fact]
    public void The_newest_list_of_tasks_counts_and_is_not_part_of_the_conversation()
    {
        var first = new TaskList([new AgentTask("One", TaskState.Open), new AgentTask("Two", TaskState.Done)]);
        var second = new TaskList([new AgentTask("Three", TaskState.InProgress)]);
        var third = new TaskList([new AgentTask("Four", TaskState.Done)]);

        _log.Add([Event(1, first)], null);
        Assert.Equal(first.Tasks, _log.Tasks!.Tasks);
        Assert.Empty(_log.Items);

        _log.Add([], [Draft(second)]);
        Assert.Equal(second.Tasks, _log.Tasks!.Tasks);
        Assert.Empty(_log.Items);

        _log.Add([Event(2, third)], []);
        Assert.Equal(third.Tasks, _log.Tasks!.Tasks);
        Assert.Empty(_log.Items);
    }
}
