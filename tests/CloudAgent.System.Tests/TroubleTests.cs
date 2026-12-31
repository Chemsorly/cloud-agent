using System.Net;
using CloudAgent.Contracts;
using CloudAgent.TestHost;

namespace CloudAgent.System.Tests;

public sealed class TroubleTests(Complete fixture) : IClassFixture<Complete>
{
    private readonly Installation _system = fixture.System;

    [Theory, InlineData("crash", TurnEnd.Interrupted), InlineData("memory", TurnEnd.OutOfMemory), InlineData("node", TurnEnd.Interrupted)]
    public async Task A_lost_runner_in_the_middle_of_a_turn_keeps_what_was_there(string what, TurnEnd reason)
    {
        var session = await _system.NewSessionAsync("count 1000 50");
        await _system.UntilStateAsync(session, SessionState.Working);
        await Task.Delay(1000);

        if (what == "node")
            _system.Cluster.Lose(session.Id);
        else
            _system.Cluster.Crash(session.Id, outOfMemory: what == "memory");

        var log = await _system.UntilAsync(session, l => l.OfType<TurnEnded>().LastOrDefault()?.Reason == reason);
        Assert.StartsWith("0 1 2 3 4 5 ", Steps.Text(log));
        Assert.Single(log.OfType<TurnStarted>());

        var next = await session.PromptAsync("model");
        log = await _system.EndOfAsync(session, next);
        Assert.Equal([new AgentText("", "small low"), new TurnEnded(TurnEnd.Done)],
            Steps.Turn(log, next).Select(e => e is AgentText text ? text with { Id = "" } : e).Where(e => e is AgentText or TurnEnded));
    }

    [Fact]
    public async Task A_runner_that_ends_at_any_moment_never_loses_or_repeats_a_prompt()
    {
        // From before the prompt is fetched until after the turn has ended.
        await Task.WhenAll(Enumerable.Range(0, 12).Select(async i =>
        {
            var session = await _system.NewSessionAsync();
            await _system.EndOfAsync(session, session.FirstPrompt);

            var prompt = await session.PromptAsync("model");
            await Task.Delay(i * 3);
            _system.Cluster.Crash(session.Id);

            var log = await _system.EndOfAsync(session, prompt);
            Assert.Single(log.OfType<TurnStarted>(), t => t.Prompt.Id == prompt.Id);
            var end = Assert.Single(Steps.Turn(log, prompt).OfType<TurnEnded>());
            Assert.Contains(end.Reason, new[] { TurnEnd.Done, TurnEnd.Interrupted });
            if (end.Reason == TurnEnd.Done)
                Assert.Equal("small low", Steps.Text(Steps.Turn(log, prompt)));
        }));
    }

    [Fact]
    public async Task Prompts_during_a_turn_wait_and_can_be_withdrawn()
    {
        var session = await _system.NewSessionAsync("count 30 50");
        var regretted = await session.PromptAsync("text");
        var kept = await session.PromptAsync("model");
        Assert.Equal(HttpStatusCode.NoContent,
            await session.BrowserAsync(HttpMethod.Delete, Routes.For(Routes.Prompt, session.Id, regretted.Id)));

        var log = await _system.EndOfAsync(session, kept);
        Assert.Equal([session.FirstPrompt.Id, kept.Id], log.OfType<TurnStarted>().Select(t => t.Prompt.Id));
        Assert.Equal(Steps.Numbers(30), Steps.Text(Steps.Turn(log, session.FirstPrompt)));
        Assert.Equal(HttpStatusCode.Conflict,
            await session.BrowserAsync(HttpMethod.Delete, Routes.For(Routes.Prompt, session.Id, kept.Id)));
    }

    [Fact]
    public async Task Of_two_answers_at_the_same_time_the_first_one_counts()
    {
        var session = await _system.NewSessionAsync("question");
        var asked = (await _system.UntilAsync(session, l => l.OfType<Question>().Any())).OfType<Question>().Single();
        Assert.Equal(SessionState.WaitingForYou, (await session.InfoAsync()).State);

        var field = asked.Fields.Single();
        var colors = field.Choices.Take(2).Select(c => c.Value).ToArray();
        var results = await Task.WhenAll(colors.Select(color => session.BrowserAsync(HttpMethod.Post,
            Routes.For(Routes.Answers, session.Id), new Answer(asked.Id, [new FieldAnswer(field.Id, [color])]))));
        Assert.Equal([HttpStatusCode.NoContent, HttpStatusCode.Conflict], results.Order());

        var log = await _system.EndOfAsync(session, session.FirstPrompt);
        Assert.Contains(colors[Array.IndexOf(results, HttpStatusCode.NoContent)], Steps.Text(log));
        Assert.DoesNotContain(colors[Array.IndexOf(results, HttpStatusCode.Conflict)], Steps.Text(log));
    }
}
