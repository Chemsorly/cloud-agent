using CloudAgent.Contracts;

namespace CloudAgent.Chat.Tests;

public sealed class ChatExportTests
{
    private static readonly DateTimeOffset Start = new(2026, 12, 30, 20, 0, 0, TimeSpan.Zero);

    private static IReadOnlyList<ChatTurn> Turns(params EventData[] data)
    {
        var (turn, log) = (0, new ChatLog());
        log.Add([.. data.Select((d, i) => new SessionEvent(i + 1, Start.AddSeconds(i), d is TurnStarted ? ++turn : turn, d.Type, d.ToJson()))], []);
        return new ChatTurns().From(log.Items);
    }

    [Fact]
    public void A_chat_becomes_a_text_with_steps_as_lines()
    {
        var turns = Turns(
            new TurnStarted(new Prompt(Guid.NewGuid(), "Fix *it*", [new AttachedFile(Guid.NewGuid(), "log.txt", "text/plain", 1)])),
            new AgentText("m1", "I'll look."),
            new ToolCall("t1", ToolKind.Command, "Bash", "for i in 1 2; do\n  echo `date`\ndone", ToolState.Failed, Output: "a very long output"),
            new ToolCall("t2", ToolKind.Subagent, "Task", "Prices", ToolState.Done),
            new ToolCall("t3", ToolKind.Read, "Read", "Read a.txt", ToolState.Done, ParentId: "t2"),
            new Question("q1", "Which colour?", [new AskingField("c", "", [new Choice("r", "Red")], false, true)], AskingState.Answered,
                null, [new FieldAnswer("c", ["r"], "but dark")]),
            new AgentText("m2", "Done.\n\n- one\n"), new TurnEnded(TurnEnd.Done),
            new TurnStarted(new Prompt(Guid.NewGuid(), "More")), new TurnEnded(TurnEnd.Interrupted));

        Assert.Equal($"""
            # Repair

            ## You, {Start.ToLocalTime():yyyy-MM-dd HH:mm}

            Fix *it*

            - Attached: log.txt

            ## Agent

            I'll look.

            - Ran `for i in 1 2; do   echo 'date' done` (failed)
            - Subagent: `Prices`
              - Read a.txt

            **Which colour?**

            Red, but dark

            Done.

            - one

            ## You, {Start.AddSeconds(8).ToLocalTime():yyyy-MM-dd HH:mm}

            More

            ## Agent

            *Interrupted*

            """.ReplaceLineEndings("\n"), ChatExport.ToMarkdown("Repair", turns));
        Assert.Equal("I'll look.\n\nDone.\n\n- one\n", ChatExport.AnswerOf(turns[0]));
    }

    [Fact]
    public void Falling_asleep_over_a_question_is_no_interruption()
    {
        var question = new Question("q1", "Which colour?", [], AskingState.Open);
        var turn = Turns(new TurnStarted(new Prompt(Guid.NewGuid(), "Paint")), question, new TurnEnded(TurnEnd.Interrupted)).Single();

        Assert.True(turn.HasOnlyWaited);
        Assert.DoesNotContain("Interrupted", ChatExport.ToMarkdown("Paint", [turn]));
        Assert.False(Turns(new TurnStarted(new Prompt(Guid.NewGuid(), "Paint")), question, new AgentText("m1", "Meanwhile"),
            new TurnEnded(TurnEnd.Interrupted)).Single().HasOnlyWaited);
    }
}
