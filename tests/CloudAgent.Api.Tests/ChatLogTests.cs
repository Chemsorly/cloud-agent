using System.Net.Http.Json;
using System.Net;
using System.Text.Json;
using CloudAgent.Contracts;
using CloudAgent.TestHost;
using static CloudAgent.TestHost.TestSession;

namespace CloudAgent.Api.Tests;

[Collection(nameof(ApiFixture))]
public sealed class ChatLogTests(ApiFixture api)
{
    [Fact]
    public async Task The_same_batch_at_the_same_time_on_two_replicas_is_stored_once_and_in_order()
    {
        var session = await api.NewSessionAsync();
        await session.BeginTurnAsync();
        using var other = api.Replicas[0].Internal(Key(session.Id));

        for (var round = 0; round < 10; round++)
        {
            var batch = session.Batch([.. Enumerable.Range(0, 20).Select(i => Event(1, new AgentText($"{round * 20 + i}", "x")))]);
            var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(i => session.PostAsync(batch, i % 2 == 0 ? null : other)));
            Assert.All(answers, a => Assert.Equal(HttpStatusCode.OK, a.StatusCode));
        }

        var texts = (await session.LogAsync()).Select(e => e.Read()).OfType<AgentText>().Select(t => t.Id);
        Assert.Equal(Enumerable.Range(0, 200).Select(i => $"{i}"), texts);
    }

    [Fact]
    public async Task Entries_of_runner_and_browser_at_the_same_time_leave_no_gap()
    {
        var session = await api.NewSessionAsync();
        await session.BeginTurnAsync();
        await session.SendAsync([.. Enumerable.Range(0, 20).Select(i => Event(1, new Question($"q{i}", "?", [], AskingState.Open)))]);

        var answering = Enumerable.Range(0, 20).Select(i =>
            session.BrowserAsync(HttpMethod.Post, Routes.For(Routes.Answers, session.Id), new Answer($"q{i}", [])));
        var writing = Task.Run(async () =>
        {
            for (var i = 0; i < 20; i++)
                await session.SendAsync(Event(1, new AgentText($"m{i}", "x")));
        });
        Assert.All(await Task.WhenAll(answering), s => Assert.Equal(HttpStatusCode.NoContent, s));
        await writing;

        // LogAsync checks the numbers.
        Assert.Equal(1 + 20 + 20 + 20, (await session.LogAsync()).Count);
    }

    [Fact]
    public async Task A_late_copy_of_an_old_batch_changes_nothing()
    {
        var session = await api.NewSessionAsync();
        await session.BeginTurnAsync();
        var old = session.Batch() with { Draft = [new Entry(1, "text", new AgentText("m1", "Hel").ToJson())] };
        await session.SendAsync(old);
        await session.SendAsync(session.Batch() with { Draft = [new Entry(1, "text", new AgentText("m1", "Hello").ToJson())] });

        await session.SendAsync(old);
        await session.StartRunnerAsync();

        // The interrupted turn keeps the text as far as it got.
        Assert.Equal("Hello", (await session.LogAsync()).Select(e => e.Read()).OfType<AgentText>().Single().Text);
    }

    [Fact]
    public async Task Data_of_an_agent_is_kept_as_it_came()
    {
        var session = await api.NewSessionAsync();
        var json = """{"id":"c1","future":{"b":1,"a":1.10},"output":"zero \u0000, emoji \ud83d\ude00"}""";
        await session.SendAsync(new RunnerEvent(DateTimeOffset.UtcNow, null, "hologram", JsonDocument.Parse(json).RootElement));

        var stored = (await session.LogAsync()).Single().Data;
        Assert.True(JsonElement.DeepEquals(JsonDocument.Parse(json).RootElement, stored), stored.GetRawText());
        Assert.Contains("1.10", stored.GetRawText());
    }

    [Fact]
    public async Task A_new_start_closes_the_open_turn_with_its_running_calls()
    {
        var session = await api.NewSessionAsync();
        ToolCall Call(string id, ToolState state, string? output = null) => new(id, ToolKind.Command, "Bash", id, state, Output: output);
        await session.BeginTurnAsync();
        await session.SendAsync(
            Event(1, Call("done", ToolState.Running)), Event(1, Call("done", ToolState.Done)), Event(1, Call("cut", ToolState.Running)));
        await session.SendAsync(session.Batch() with { Draft = [new Entry(1, "tool", Call("cut", ToolState.Running, "half").ToJson())] });
        var logged = (await session.LogAsync()).Count;

        var started = await session.StartRunnerAsync();
        await session.StartRunnerAsync(session.StartId);

        Assert.Equal(1, started.LastTurn);
        Assert.Equal([Call("cut", ToolState.Interrupted, "half"), new TurnEnded(TurnEnd.Interrupted)],
            (await session.LogAsync()).Skip(logged).Select(e => e.Read()));
        Assert.Equal(SessionState.Ready, (await session.InfoAsync()).State);
    }

    [Fact]
    public async Task A_new_start_keeps_the_list_of_tasks()
    {
        var session = await api.NewSessionAsync();
        var tasks = new TaskList([new AgentTask("Read", TaskState.Done), new AgentTask("Run", TaskState.InProgress)]);
        await session.BeginTurnAsync();
        await session.SendAsync(session.Batch() with { Draft = [new Entry(1, "tasks", tasks.ToJson())] });
        var logged = (await session.LogAsync()).Count;

        var started = await session.StartRunnerAsync();
        await session.StartRunnerAsync(session.StartId);

        Assert.Equal(1, started.LastTurn);
        var entries = (await session.LogAsync()).Skip(logged).Select(e => e.Read()).ToList();
        Assert.Equal(tasks.Tasks, Assert.IsType<TaskList>(entries[0]).Tasks);
        Assert.Equal(new TurnEnded(TurnEnd.Interrupted), entries[1]);
        Assert.Equal(SessionState.Ready, (await session.InfoAsync()).State);
    }

    [Fact]
    public async Task A_runner_that_was_replaced_can_not_write()
    {
        var session = await api.NewSessionAsync();
        var old = session.Batch(Event(null, new AgentText("m1", "late")));
        await session.StartRunnerAsync();

        Assert.Equal(HttpStatusCode.Conflict, (await session.PostAsync(old)).StatusCode);
        Assert.Empty(await session.LogAsync());
    }

    [Fact]
    public async Task What_an_agent_says_about_its_login_is_not_in_the_chat()
    {
        var session = await api.NewSessionAsync();

        await session.SendAsync(Event(null, new Account(LoginState.Valid)), Event(null, new SessionChanged("Typo", "haiku", "high")));

        Assert.Equal(["session"], (await session.LogAsync()).Select(e => e.Type));
        var info = await session.InfoAsync();
        Assert.Equal(("Typo", new ModelChoice("haiku", "high")), (info.Name, info.Model));
    }

    [Fact]
    public async Task A_long_history_begins_with_the_newest_entries_and_older_ones_come_on_request()
    {
        var session = await api.NewSessionAsync();
        await session.BeginTurnAsync();
        for (var i = 0; i < 4; i++)
            await session.SendAsync([.. Enumerable.Range(0, 200).Select(n => Event(1, new AgentText($"{i} {n}", "Text")))]);

        using var stream = await session.Browser.GetStreamAsync(Routes.For(Routes.Stream, session.Id));
        var first = System.Net.ServerSentEvents.SseParser.Create(stream).EnumerateAsync().GetAsyncEnumerator();
        await first.MoveNextAsync();
        var part = System.Text.Json.JsonSerializer.Deserialize<StreamPart>(first.Current.Data, ContractJson.Options)!;
        Assert.Equal((300, 502, 801), (part.Events.Count, part.Events[0].Seq, part.Events[^1].Seq));

        async Task<(int, long?)> BeforeAsync(long seq)
        {
            var page = await session.Browser.GetFromJsonAsync<EventPage>($"{Routes.For(Routes.Events, session.Id)}?before={seq}", ContractJson.Options);
            return (page!.Events.Count, page.Events.FirstOrDefault()?.Seq);
        }
        Assert.Equal((300, 202L), await BeforeAsync(502));
        Assert.Equal((201, 1L), await BeforeAsync(202));
        Assert.Equal((0, null), await BeforeAsync(1));
    }
}
