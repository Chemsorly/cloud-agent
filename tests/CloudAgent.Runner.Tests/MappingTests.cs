using System.Text.Json;
using System.Text.Json.Nodes;
using CloudAgent.Acp;
using CloudAgent.Contracts;
using CloudAgent.Runner.Agents;

namespace CloudAgent.Runner.Tests;

/// <summary>Messages as agents really send them, from <c>tests/acp-messages</c>, and what the chat log makes of them.</summary>
public sealed class MappingTests
{
    private readonly Clock _clock = new();

    private Chat NewChat(string agent, bool turn = true)
    {
        var chat = new Chat(AgentMapping.For(agent), _clock);
        if (turn)
            chat.BeginTurn(1, new Prompt(Guid.NewGuid(), "Go"));
        return chat;
    }

    private static IEnumerable<JsonElement> Messages(string file) =>
        File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "acp-messages", $"{file}.jsonl"))
            .Select(l => JsonDocument.Parse(l).RootElement);

    private static void Play(Chat chat, string file, int? most = null)
    {
        foreach (var message in Messages(file).Take(most ?? int.MaxValue))
            if (message.GetProperty("params").TryGetProperty("update", out var update))
                chat.Handle(new AcpUpdate("s1", update.GetProperty("sessionUpdate").GetString()!, update));
            else if (!message.TryGetProperty("id", out _))
                chat.Handle(message.GetProperty("method").GetString()!, message.GetProperty("params"));
    }

    private static void Update(Chat chat, string json)
    {
        var update = JsonDocument.Parse(json).RootElement;
        chat.Handle(new AcpUpdate("s1", update.GetProperty("sessionUpdate").GetString()!, update));
    }

    private static List<EventData> Log(Chat chat) => [.. chat.Take(1000).Events.Select(e => e.Read()!)];

    private static List<EventData> Draft(Chat chat) => [.. chat.Take(1000).Draft.Select(e => e.Read()!)];

    [Theory, InlineData("claude", "# Hello\n\n| A |"), InlineData("opencode", "Hello")]
    public void Text_is_a_draft_until_it_is_finished(string agent, string text)
    {
        var chat = NewChat(agent);
        Play(chat, $"{agent}/text");

        Assert.Equal(text, Draft(chat).OfType<AgentText>().Single().Text);
        chat.EndTurn(TurnEnd.Done);
        var log = Log(chat);
        Assert.Equal(text, log.OfType<AgentText>().Single().Text);
        Assert.Single(log.OfType<Usage>());
        Assert.Equal(new TurnEnded(TurnEnd.Done), log[^1]);
        Assert.Empty(Draft(chat));
    }

    [Fact]
    public void A_thought_ends_where_the_answer_begins()
    {
        var chat = NewChat("opencode");
        Play(chat, "opencode/text");

        Assert.Equal("The user greets.", Log(chat).OfType<AgentThought>().Single().Text);
        Assert.Equal(new Usage(6287, 1000000, new Cost(0.001752546m, "USD")), NewUsage());

        Usage NewUsage()
        {
            chat.EndTurn(TurnEnd.Done);
            return Log(chat).OfType<Usage>().Single();
        }
    }

    [Theory, InlineData("claude", "Edit", "Edit notes.txt", "alpha\nbeta\ngamma"), InlineData("opencode", "edit", "edit", "alpha\nbeta\n")]
    public void A_change_arrives_in_pieces_and_the_last_diff_counts(string agent, string name, string title, string before)
    {
        var chat = NewChat(agent);
        Play(chat, $"{agent}/edit", most: 1);
        Assert.Equal(ToolState.Running, Log(chat).OfType<ToolCall>().Single().State);

        chat = NewChat(agent);
        Play(chat, $"{agent}/edit");
        var calls = Log(chat).OfType<ToolCall>().ToList();

        Assert.Equal([ToolState.Running, ToolState.Done], calls.Select(c => c.State));
        var call = calls[^1];
        Assert.Equal((ToolKind.Change, name, title), (call.Kind, call.Name, call.Title));
        var diff = Assert.Single(call.Diffs!);
        Assert.Equal((before, before.Replace("beta", "delta")), (diff.OldText, diff.NewText));
        Assert.Equal("/drive/workspace/notes.txt", diff.Path);
        Assert.NotNull(call.Input);
    }

    [Theory, InlineData("claude", "x86_64"), InlineData("opencode", "x86_64\n")]
    public void Output_of_a_command_is_plain_text(string agent, string output)
    {
        var chat = NewChat(agent);
        Play(chat, $"{agent}/command", most: 2);
        Assert.Equal(("uname -m", ToolState.Running, null),
            Draft(chat).OfType<ToolCall>().Select(c => (c.Title, c.State, c.Output)).Single());
        Play(chat, $"{agent}/command");

        var call = Log(chat).OfType<ToolCall>().Last();
        Assert.Equal((ToolKind.Command, ToolState.Done, output), (call.Kind, call.State, call.Output));
    }

    [Theory, InlineData("claude"), InlineData("opencode")]
    public void A_stopped_command_is_cancelled_and_not_failed(string agent)
    {
        var chat = NewChat(agent);
        Play(chat, $"{agent}/command-cancelled");

        var call = Log(chat).OfType<ToolCall>().Last();
        Assert.Equal(ToolState.Cancelled, call.State);
        Assert.DoesNotContain("doesn't want", call.Output ?? "");
    }

    [Theory, InlineData("claude"), InlineData("opencode")]
    public void A_question_looks_the_same_from_every_agent(string agent)
    {
        var chat = NewChat(agent);
        Play(chat, $"{agent}/question");
        // It comes as a tool call too, and one of the two is enough.
        Assert.Empty(Log(chat).OfType<ToolCall>());

        var request = Messages($"{agent}/question").Last().GetProperty("params").ToNode();
        var question = Questions.ToQuestion("q", AgentMapping.For(agent).QuestionText(request), request);
        Assert.Equal("Which colour do you want?", question.Text);
        var field = Assert.Single(question.Fields);
        Assert.Equal(("Colour", true, false, null), (field.Title, field.FreeText, field.Multiple, field.Description));
        Assert.Equal(["red", "green"], field.Choices.Select(c => c.Value));

        var form = Questions.ToForm([new FieldAnswer(field.Id, ["green"], "but dark")], request)!;
        Assert.Equal($$"""{"{{field.Id}}":"green","{{field.Id}}_custom":"but dark"}""", form.ToJsonString());
        Assert.Null(Questions.ToForm(null, request));
    }

    [Fact]
    public void Forms_of_other_kinds_get_answers_of_the_right_type()
    {
        var request = JsonDocument.Parse("""
            {"requestedSchema":{"properties":{
              "sure":{"type":"boolean"},"count":{"type":"integer"},"name":{"type":"string"},
              "many":{"type":"array","items":{"anyOf":[{"const":"a","title":"A"},{"const":"b"}]}},"plain":{"enum":["x","y"]}}}}
            """).RootElement.ToNode();
        var question = Questions.ToQuestion("q", "?", request);
        Assert.Equal([2, 0, 0, 2, 2], question.Fields.Select(f => f.Choices.Count));
        Assert.Equal([false, true, true, false, false], question.Fields.Select(f => f.FreeText));
        Assert.Equal([false, false, false, true, false], question.Fields.Select(f => f.Multiple));

        var form = Questions.ToForm(
        [
            new("sure", ["true"]), new("count", [], "7"), new("name", [], "Bo"), new("many", ["a", "b"]), new("plain", ["y"])
        ], request)!;
        Assert.Equal("""{"sure":true,"count":7,"name":"Bo","many":["a","b"],"plain":"y"}""", form.ToJsonString());
    }

    [Fact]
    public void Limits_belong_to_the_account()
    {
        var chat = NewChat("claude", turn: false);
        Play(chat, "claude/limits");
        Play(chat, "claude/limits");

        var account = (Account)Assert.Single(Log(chat));
        Assert.Equal(LoginState.Valid, account.Login);
        Assert.Equal([("five_hour", 3), ("seven_day", 92)], account.Limits!.Select(l => (l.Id, l.UsedPercent)));
        Assert.Equal(new DateTimeOffset(2026, 1, 1, 1, 10, 0, default), account.Limits![0].ResetsAt);
    }

    [Theory]
    [InlineData("opencode/no-credits", TurnEnd.LimitReached), InlineData("claude/limit-used", TurnEnd.LimitReached)]
    [InlineData("opencode/quota", TurnEnd.LimitReached), InlineData("claude/server-busy", TurnEnd.Failed)]
    public void A_used_up_limit_is_not_the_same_as_a_busy_server(string file, TurnEnd expected)
    {
        foreach (var error in Messages(file).Select(m => m.GetProperty("error")))
        {
            var exception = new AcpErrorException(
                error.GetProperty("code").GetInt32(), error.GetProperty("message").GetString()!, error.GetProperty("data"));
            Assert.Equal(expected, TurnFailure.ReasonOf(exception));
            Assert.Equal(error.GetProperty("message").GetString(), TurnFailure.TextOf(exception));
        }
    }

    [Fact]
    public void An_expired_login_is_recognised()
    {
        Assert.Equal(TurnEnd.LoginExpired, TurnFailure.ReasonOf(new AcpErrorException(AcpErrorCodes.AuthRequired, "x")));
        Assert.Equal(TurnEnd.Failed, TurnFailure.ReasonOf(new AcpErrorException(1, "x")));
    }

    [Theory]
    [InlineData("""{"model":"go/a","provider":{"go":{"options":{"apiKey":"x"},"models":{"a":{}}},"cc":{"models":{"maker/b":{},"mine":{"id":"maker/c"}}},"own":{"models":{"z":{}}}}}""", "go:a cc:maker/b,maker/c")]
    [InlineData("""{"model":"go/a#high","agents":{"title":{"model":"cc/maker/b"}},"providers":{"go":{"settings":{"apiKey":"x"}},"cc":{}}}""", "go:a cc:maker/b")]
    [InlineData("""{"small_model":"go/fast"}""", "go:fast")]
    [InlineData("{ not json", ""), InlineData(null, "")]
    public void OpenCode_knows_only_the_models_of_the_configuration(string? configuration, string expected)
    {
        var folder = Directory.CreateTempSubdirectory().FullName;
        var catalog = Path.Combine(folder, "all.json");
        File.WriteAllText(catalog, """
            {"go":{"api":"https://go.example.com","models":{"a":{"name":"A"},"fast":{},"expensive":{}}},
             "cc":{"models":{"maker/b":{},"maker/c":{},"maker/expensive":{}}},"free":{"models":{"a":{}}}}
            """);

        new OpenCodeMapping(catalog).WriteSettings(folder,
            [configuration is null ? new Variable("COMMANDCODE_API_KEY", "x") : new Variable("OPENCODE_CONFIG_CONTENT", configuration)]);

        var models = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, ".config", "opencode", "models.json")))!.AsObject();
        Assert.Equal(expected, string.Join(' ', models.Select(p => $"{p.Key}:{string.Join(',', p.Value!["models"]!.AsObject().Select(m => m.Key))}")));
        if (models["go"] is { } go)
            Assert.Equal("https://go.example.com", (string?)go["api"]);
    }

    [Fact]
    public void Calls_that_are_running_end_with_the_turn()
    {
        var chat = NewChat("claude");
        Play(chat, "claude/command", most: 2);
        chat.EndTurn(TurnEnd.Cancelled);

        Assert.Equal(ToolState.Cancelled, Log(chat).OfType<ToolCall>().Last().State);
        Assert.Empty(Draft(chat));
    }

    [Fact]
    public void Text_after_the_end_of_a_turn_is_finished_when_it_gets_quiet()
    {
        var chat = NewChat("claude", turn: false);
        Play(chat, "claude/text", most: 2);
        Assert.Empty(Log(chat));
        Assert.True(chat.HasLooseText);

        _clock.Now += TimeSpan.FromSeconds(2);
        var entry = chat.Take(10).Events.Single();
        Assert.Null(entry.Turn);
        Assert.IsType<AgentText>(entry.Read());
        Assert.False(chat.HasLooseText);
    }

    [Fact]
    public void Repeated_history_and_known_side_messages_add_nothing_but_the_unknown_is_kept()
    {
        var chat = NewChat("claude", turn: false);
        chat.Mute(true);
        Play(chat, "claude/text");
        Play(chat, "claude/command");
        chat.Mute(false);
        Update(chat, """{"sessionUpdate":"available_commands_update"}""");
        chat.Handle("_auth/status_update", JsonDocument.Parse("{}").RootElement);
        Assert.Empty(Log(chat));

        Update(chat, """{"sessionUpdate":"hologram","depth":3}""");
        var other = (OtherMessage)Assert.Single(Log(chat));
        Assert.Equal(("hologram", 3), (other.Name, other.Message.GetProperty("depth").GetInt32()));
    }

    [Fact]
    public void Calls_of_a_subagent_know_their_parent_and_its_text_stays_out()
    {
        var chat = NewChat("claude");
        Update(chat, """{"sessionUpdate":"tool_call","toolCallId":"c1","name":"Task","kind":"think","status":"pending"}""");
        Update(chat, """
            {"sessionUpdate":"tool_call","toolCallId":"c2","name":"Read","kind":"read","_meta":{"claudeCode":{"parentToolUseId":"c1"}}}
            """);
        Update(chat, """
            {"sessionUpdate":"agent_message_chunk","content":{"text":"psst"},"_meta":{"claudeCode":{"parentToolUseId":"c1"}}}
            """);

        Assert.Equal([(ToolKind.Subagent, null), (ToolKind.Read, "c1")],
            Log(chat).OfType<ToolCall>().Select(c => (c.Kind, c.ParentId)));
        Assert.Empty(Draft(chat).OfType<AgentText>());
    }

    [Fact]
    public void Long_things_are_cut()
    {
        var (text, cut) = Limits.Shorten(new string('a', 60_000) + "😀" + new string('b', 60_000));
        Assert.True(cut);
        Assert.InRange(text.Length, 99_000, 100_200);
        Assert.StartsWith("aaa", text);
        Assert.EndsWith("bbb", text);

        var lines = Enumerable.Range(1, 5000).Select(i => $"line {i}").ToArray();
        var changed = (string[])lines.Clone();
        changed[2999] = "changed";
        var diff = Limits.Shorten(new FileDiff("a.txt", string.Join('\n', lines), string.Join('\n', changed)));
        Assert.Equal((2997, null), (diff.Line, diff.Cut));
        Assert.Equal("line 2997\nline 2998\nline 2999\nchanged\nline 3001\nline 3002\nline 3003", diff.NewText);

        var input = Limits.Shorten(JsonDocument.Parse($$"""{"path":"a","content":"{{new string('x', 200_000)}}"}""").RootElement.ToNode());
        Assert.Equal("a", input!.Value.GetProperty("path").GetString());
        Assert.InRange(input.Value.GetRawText().Length, 9_000, 12_000);
    }

    [Fact]
    public void A_picture_of_a_tool_keeps_its_id()
    {
        var chat = NewChat("claude");
        const string update = """
            {"sessionUpdate":"tool_call_update","toolCallId":"c1","status":"completed",
             "content":[{"type":"content","content":{"type":"image","data":"AQID","mimeType":"image/png"}}]}
            """;
        Update(chat, update);
        Update(chat, update);

        var (events, _, pictures) = chat.Take(1000);
        var call = Assert.Single(events.Select(e => e.Read()).OfType<ToolCall>());
        var picture = Assert.Single(call.Pictures!);
        Assert.Equal(new byte[] { 1, 2, 3 }, pictures[picture.File].Content);
        Assert.Equal("image/png", pictures[picture.File].MediaType);
        Assert.Empty(chat.Take(1000).Pictures);

        var other = NewChat("claude");
        Update(other, update);
        var otherCall = Assert.Single(other.Take(1000).Events.Select(e => e.Read()).OfType<ToolCall>());
        Assert.NotEqual(picture.File, Assert.Single(otherCall.Pictures!).File);
    }

    [Theory]
    [InlineData("not base64!", "image/png")]
    [InlineData("AQID", "image/svg+xml")]
    public void A_broken_picture_of_a_tool_is_left_out(string data, string type)
    {
        var chat = NewChat("claude");
        Update(chat, $$$"""
            {"sessionUpdate":"tool_call_update","toolCallId":"c1","status":"completed",
             "content":[{"type":"content","content":{"type":"image","data":"{{{data}}}","mimeType":"{{{type}}}"}}]}
            """);

        var (events, _, pictures) = chat.Take(1000);
        var call = Assert.Single(events.Select(e => e.Read()).OfType<ToolCall>());
        Assert.Null(call.Pictures);
        Assert.Empty(pictures);
    }

    [Fact]
    public void Pictures_of_a_call_stay_until_its_last_entry_is_taken()
    {
        var chat = NewChat("claude", turn: false);
        Update(chat, """
            {"sessionUpdate":"tool_call_update","toolCallId":"c1","status":"completed",
             "content":[{"type":"content","content":{"type":"image","data":"AQID","mimeType":"image/png"}}]}
            """);
        Update(chat, """
            {"sessionUpdate":"tool_call_update","toolCallId":"c1","status":"completed",
             "content":[{"type":"content","content":{"type":"image","data":"AQID","mimeType":"image/png"}},
                         {"type":"content","content":{"type":"text","text":"hello"}}]}
            """);

        var (first, _, firstPictures) = chat.Take(1);
        var (second, _, secondPictures) = chat.Take(1);
        var (_, _, noPictures) = chat.Take(1);
        Assert.Single(first);
        Assert.Single(second);
        var id = Assert.Single(Assert.Single(first.Select(e => e.Read()).OfType<ToolCall>()).Pictures!).File;
        Assert.Equal(id, Assert.Single(Assert.Single(second.Select(e => e.Read()).OfType<ToolCall>()).Pictures!).File);
        Assert.Single(firstPictures);
        Assert.Single(secondPictures);
        Assert.Empty(noPictures);
    }

    [Fact]
    public void A_tool_call_has_at_most_ten_pictures()
    {
        var chat = NewChat("claude");
        var items = string.Join(',', Enumerable.Range(0, 11).Select(i =>
            $$$"""{"type":"content","content":{"type":"image","data":"{{{Convert.ToBase64String(new[] { (byte)i })}}}","mimeType":"image/png"}}"""));
        Update(chat, $$$"""
            {"sessionUpdate":"tool_call_update","toolCallId":"c1","status":"completed","content":[{{{items}}}]}
            """);

        var (events, _, pictures) = chat.Take(1000);
        var call = Assert.Single(events.Select(e => e.Read()).OfType<ToolCall>());
        Assert.Equal(10, call.Pictures!.Count);
        Assert.Equal(10, pictures.Count);
    }

    [Fact]
    public void A_picture_of_a_tool_over_the_size_limit_is_left_out()
    {
        var mostBase64 = (int)((Picture.MostBytes + 2) / 3 * 4);
        var data = new string('A', mostBase64);
        AssertNoPicture(data);
        AssertNoPicture(data + "AAAA");

        void AssertNoPicture(string data)
        {
            var chat = NewChat("claude");
            Update(chat, $$$"""
                {"sessionUpdate":"tool_call_update","toolCallId":"c1","status":"completed",
                 "content":[{"type":"content","content":{"type":"image","data":"{{{data}}}","mimeType":"image/png"}}]}
                """);
            var (events, _, pictures) = chat.Take(1000);
            Assert.Null(Assert.Single(events.Select(e => e.Read()).OfType<ToolCall>()).Pictures);
            Assert.Empty(pictures);
        }
    }

    [Fact]
    public void The_list_of_tasks_is_a_draft_until_the_turn_ends()
    {
        var chat = NewChat("claude");
        Play(chat, "claude/tasks");

        var (events, draft, _) = chat.Take(1000);
        var taskList = Assert.Single(draft.Select(e => e.Read()).OfType<TaskList>());
        Assert.Equal([TaskState.Done, TaskState.InProgress, TaskState.Open], taskList.Tasks.Select(t => t.State));
        Assert.DoesNotContain(events.Select(e => e.Read()), e => e is TaskList or OtherMessage);

        chat.EndTurn(TurnEnd.Done);
        var log = Log(chat);
        var logged = Assert.Single(log.OfType<TaskList>());
        Assert.Equal(taskList.Tasks, logged.Tasks);
        Assert.IsType<TurnEnded>(log[^1]);
        Assert.True(log.IndexOf(logged) < log.IndexOf(log[^1]));
        Assert.DoesNotContain(log, e => e is OtherMessage);
        Assert.Empty(Draft(chat));

        var muted = NewChat("claude", turn: false);
        muted.Mute(true);
        Play(muted, "claude/tasks");
        Assert.Empty(Log(muted));
        Assert.Empty(Draft(muted));
    }

    [Fact]
    public void A_list_of_tasks_maps_an_unknown_status_to_open_and_logs_an_empty_list()
    {
        var chat = NewChat("claude");
        Update(chat, """
            {"sessionUpdate":"plan","entries":[
              {"content":"A","status":"blocked"},{"content":"B"},{"content":"C","status":"in_progress"}]}
            """);
        var tasks = Assert.Single(Draft(chat).OfType<TaskList>());
        Assert.Equal([TaskState.Open, TaskState.Open, TaskState.InProgress], tasks.Tasks.Select(t => t.State));

        Update(chat, """{"sessionUpdate":"plan","entries":[]}""");
        Assert.Empty(Assert.Single(Draft(chat).OfType<TaskList>()).Tasks);

        chat.EndTurn(TurnEnd.Done);
        Assert.Empty(Assert.Single(Log(chat).OfType<TaskList>()).Tasks);
    }

    [Fact]
    public void A_list_of_tasks_outside_a_turn_goes_into_the_log_at_once()
    {
        var chat = NewChat("claude", turn: false);
        Update(chat, """{"sessionUpdate":"plan","entries":[{"content":"Read","status":"pending"}]}""");

        var tasks = Assert.Single(Log(chat).OfType<TaskList>());
        Assert.Equal([new AgentTask("Read", TaskState.Open)], tasks.Tasks);
        Assert.Empty(Draft(chat));
    }

    [Fact]
    public void A_new_turn_clears_the_list_of_tasks_of_the_previous_one()
    {
        var chat = NewChat("claude");
        Update(chat, """{"sessionUpdate":"plan","entries":[{"content":"Old","status":"pending"}]}""");
        Assert.Single(Draft(chat).OfType<TaskList>());

        chat.BeginTurn(2, new Prompt(Guid.NewGuid(), "Again"));
        Assert.Empty(Draft(chat).OfType<TaskList>());
    }

    [Fact]
    public void A_subagent_plan_does_not_replace_the_list_of_the_agent()
    {
        var chat = NewChat("claude");
        Update(chat, """{"sessionUpdate":"plan","entries":[{"content":"Main","status":"in_progress"}]}""");
        Update(chat, """
            {"sessionUpdate":"plan","_meta":{"claudeCode":{"parentToolUseId":"c1"}},
             "entries":[{"content":"Child","status":"completed"}]}
            """);

        var (events, draft, _) = chat.Take(1000);
        var tasks = Assert.Single(draft.Select(e => e.Read()).OfType<TaskList>());
        Assert.Equal([new AgentTask("Main", TaskState.InProgress)], tasks.Tasks);
        Assert.DoesNotContain(events.Select(e => e.Read()), e => e is TaskList or OtherMessage);

        var child = NewChat("claude", turn: false);
        Update(child, """
            {"sessionUpdate":"plan","_meta":{"claudeCode":{"parentToolUseId":"c1"}},
             "entries":[{"content":"Child","status":"completed"}]}
            """);
        Assert.Empty(Log(child));
        Assert.Empty(Draft(child));
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
