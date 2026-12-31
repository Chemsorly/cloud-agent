using System.Net;
using CloudAgent.Contracts;
using Npgsql;
using CloudAgent.TestHost;
using static CloudAgent.TestHost.TestSession;

namespace CloudAgent.Api.Tests;

[Collection(nameof(ApiFixture))]
public sealed class InboxTests(ApiFixture api)
{
    [Fact]
    public async Task A_prompt_that_is_sent_again_runs_once()
    {
        var session = await api.NewSessionAsync();
        var address = Routes.For(Routes.Prompts, session.Id);
        Assert.Equal(HttpStatusCode.OK, await session.BrowserAsync(HttpMethod.Post, Routes.Sessions, session.New()));
        Assert.Single(await session.InboxAsync());

        await session.BeginTurnAsync();
        Assert.Equal(HttpStatusCode.NoContent, await session.BrowserAsync(HttpMethod.Post, address, session.FirstPrompt));

        Assert.Empty(await session.InboxAsync());
        Assert.Null((await session.InfoAsync()).Waiting);
    }

    [Fact]
    public async Task Prompts_wait_in_order_and_are_shown_as_waiting()
    {
        var session = await api.NewSessionAsync(start: false);
        Assert.Equal(SessionState.Starting, (await session.InfoAsync()).State);
        Prompt[] more = [new(Guid.NewGuid(), "Second"), new(Guid.NewGuid(), "Third")];
        foreach (var prompt in more)
            await session.BrowserAsync(HttpMethod.Post, Routes.For(Routes.Prompts, session.Id), prompt);

        Assert.Equal(["Hello", "Second", "Third"], (await session.InboxAsync()).Select(i => i.Prompt!.Text));
        Assert.Equal(["Hello", "Second", "Third"], (await session.InfoAsync()).Waiting!.Select(p => p.Text));
    }

    [Fact]
    public async Task A_withdrawn_prompt_does_not_run_even_if_the_runner_has_it_already()
    {
        var session = await api.NewSessionAsync();
        var address = Routes.For(Routes.Prompt, session.Id, session.FirstPrompt.Id);
        Assert.Equal(HttpStatusCode.NoContent, await session.BrowserAsync(HttpMethod.Delete, address));
        var batch = session.Batch(Event(1, new TurnStarted(session.FirstPrompt)));

        // The same answer when it is asked again.
        Assert.Equal([session.FirstPrompt.Id], (await session.SendAsync(batch)).Refused!);
        Assert.Equal([session.FirstPrompt.Id], (await session.SendAsync(batch)).Refused!);
        Assert.Empty(await session.LogAsync());
        Assert.Equal(SessionState.Ready, (await session.InfoAsync()).State);
    }

    [Fact]
    public async Task A_prompt_that_runs_can_not_be_withdrawn()
    {
        var session = await api.NewSessionAsync();
        Assert.Empty((await session.BeginTurnAsync()).Refused!);

        Assert.Equal(HttpStatusCode.Conflict, await session.BrowserAsync(
            HttpMethod.Delete, Routes.For(Routes.Prompt, session.Id, session.FirstPrompt.Id)));
        Assert.Equal(SessionState.Working, (await session.InfoAsync()).State);
    }

    [Fact]
    public async Task Only_the_first_answer_counts()
    {
        var session = await api.NewSessionAsync();
        await session.BeginTurnAsync();
        await session.SendAsync(Event(1, new Question("q1", "Colour?", [], AskingState.Open)));
        Assert.Equal(SessionState.WaitingForYou, (await session.InfoAsync()).State);

        var answers = await Task.WhenAll(new[] { "red", "blue" }.Select(colour => session.BrowserAsync(
            HttpMethod.Post, Routes.For(Routes.Answers, session.Id), new Answer("q1", [new FieldAnswer("f", [colour])]))));

        Assert.Equal([HttpStatusCode.NoContent, HttpStatusCode.Conflict], answers.Order());
        var item = Assert.Single(await session.InboxAsync(), i => i.Kind == InboxKind.Answer);
        var logged = (Question)(await session.LogAsync())[^1].Read()!;
        Assert.Equal(AskingState.Answered, logged.State);
        Assert.Equal(item.Answer!.Fields!.Single().Values, logged.Answers!.Single().Values);

        // The runner reports the same question as answered: that adds nothing.
        var count = (await session.LogAsync()).Count;
        await session.SendAsync(session.Batch(Event(1, logged)) with { Handled = [item.Id] });
        Assert.Equal(count, (await session.LogAsync()).Count);
        Assert.Empty(await session.InboxAsync());
        Assert.Equal(SessionState.Working, (await session.InfoAsync()).State);
    }

    [Fact]
    public async Task A_question_is_closed_with_its_turn_but_stays_open_when_the_runner_is_lost()
    {
        var ended = await api.NewSessionAsync();
        await ended.BeginTurnAsync();
        await ended.SendAsync(Event(1, new Question("q1", "?", [], AskingState.Open)));
        await ended.SendAsync(Event(1, new TurnEnded(TurnEnd.Cancelled)));
        Assert.Equal([AskingState.Open, AskingState.Dismissed],
            (await ended.LogAsync()).Select(e => e.Read()).OfType<Question>().Select(q => q.State));

        var lost = await api.NewSessionAsync();
        await lost.BeginTurnAsync();
        await lost.SendAsync(Event(1, new Question("q1", "?", [], AskingState.Open)));
        await lost.StartRunnerAsync();
        Assert.Equal(SessionState.WaitingForYou, (await lost.InfoAsync()).State);
        Assert.Equal(HttpStatusCode.NoContent, await lost.BrowserAsync(
            HttpMethod.Post, Routes.For(Routes.Answers, lost.Id), new Answer("q1")));
    }

    [Fact]
    public async Task Stop_is_meant_for_the_running_turn_only()
    {
        var session = await api.NewSessionAsync();
        var address = Routes.For(Routes.Stop, session.Id);
        await session.BrowserAsync(HttpMethod.Post, address);
        Assert.DoesNotContain(await session.InboxAsync(), i => i.Kind == InboxKind.Stop);

        await session.BeginTurnAsync();
        await session.BrowserAsync(HttpMethod.Post, address);
        Assert.Equal(1, Assert.Single(await session.InboxAsync()).Turn);

        await session.SendAsync(Event(1, new TurnEnded(TurnEnd.Done)));
        Assert.Empty(await session.InboxAsync());
    }

    [Fact]
    public async Task A_change_is_announced_once_it_can_be_read()
    {
        var session = await api.NewSessionAsync();
        await using var listener = new NpgsqlConnection(api.Postgres);
        await listener.OpenAsync();
        var heard = new List<string>();
        listener.Notification += (_, n) => heard.Add(n.Payload);
        await using (var listen = new NpgsqlCommand("listen session", listener))
            await listen.ExecuteNonQueryAsync();

        await session.SendAsync(Event(null, new AgentText("m1", "news")));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!heard.Contains($"{session.Id}"))
            await listener.WaitAsync(timeout.Token);

        Assert.Single(await session.LogAsync());
    }
}
