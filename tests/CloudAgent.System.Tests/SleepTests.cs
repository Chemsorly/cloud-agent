using CloudAgent.Contracts;
using CloudAgent.TestHost;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CloudAgent.System.Tests;

public sealed class SleepTests(Sleepy fixture) : IClassFixture<Sleepy>
{
    private readonly Installation _system = fixture.System;

    [Fact]
    public async Task An_idle_session_falls_asleep_and_the_next_prompt_wakes_it_up_again()
    {
        var session = await _system.NewSessionAsync();
        await _system.EndOfAsync(session, session.FirstPrompt);
        Assert.NotNull((await session.InfoAsync()).AwakeUntil);
        await AsleepAsync(session);

        var next = await session.PromptAsync("model");
        await _system.EndOfAsync(session, next);
        Assert.Equal(2, _system.Cluster.Created[session.Id]);
    }

    [Fact]
    public async Task A_working_agent_is_not_idle()
    {
        var session = await _system.NewSessionAsync("quiet 4000");
        var log = await _system.EndOfAsync(session, session.FirstPrompt);

        Assert.Equal(TurnEnd.Done, log.OfType<TurnEnded>().Single().Reason);
        Assert.Equal(1, _system.Cluster.Created[session.Id]);
    }

    [Fact]
    public async Task A_question_can_be_answered_after_its_pod_is_gone()
    {
        var session = await _system.NewSessionAsync("question");
        await _system.UntilStateAsync(session, SessionState.WaitingForYou);
        await AsleepAsync(session);

        var asked = (await session.LogAsync()).Select(e => e.Read()).OfType<Question>().Single();
        var field = asked.Fields.Single();

        // On the screen it still is a question, not an accident.
        var page = await (await Shared.Browsers).OpenAsync(_system.Address, session.User);
        var group = page.Locator("section").Filter(new() { Has = page.GetByRole(AriaRole.Heading, new() { Name = "Needs you" }) });
        await group.GetByText(asked.Text).ClickAsync();
        await Expect(page.Locator(".askcard")).ToBeVisibleAsync();
        await Expect(group.GetByText(asked.Text)).ToBeVisibleAsync();
        await Expect(page.GetByText("your answer wakes it up")).ToBeVisibleAsync();
        await Expect(page.GetByText("Interrupted")).ToHaveCountAsync(0);

        await session.BrowserAsync(HttpMethod.Post, Routes.For(Routes.Answers, session.Id),
            new Answer(asked.Id, [new FieldAnswer(field.Id, [field.Choices[1].Value])]));

        var log = await _system.UntilAsync(session, l => l.OfType<TurnEnded>().Count() == 2);
        Assert.Equal([TurnEnd.Interrupted, TurnEnd.Done], log.OfType<TurnEnded>().Select(t => t.Reason));
        Assert.Equal(AskingState.Answered, log.OfType<Question>().Last().State);
        Assert.Equal($"You asked: {asked.Text}\n\nMy answer: {field.Choices[1].Label}", log.OfType<TurnStarted>().Last().Prompt.Text);
    }

    [Fact]
    public async Task A_prompt_at_the_moment_of_falling_asleep_is_never_lost()
    {
        // Around the two seconds after which a session falls asleep, and the pod is deleted shortly after.
        await Task.WhenAll(Enumerable.Range(0, 16).Select(async i =>
        {
            var session = await _system.NewSessionAsync();
            await _system.EndOfAsync(session, session.FirstPrompt);
            await Task.Delay(1800 + i * 40);

            var prompt = await session.PromptAsync("model");
            var log = await _system.EndOfAsync(session, prompt);
            Assert.Equal("small low", Steps.Text(log));
            Assert.Equal([TurnEnd.Done, TurnEnd.Done], log.OfType<TurnEnded>().Select(t => t.Reason));
        }));
    }

    private async Task AsleepAsync(TestSession session)
    {
        await _system.UntilStateAsync(session, SessionState.Asleep);
        while ((await _system.Cluster.ListAsync(default)).Single(s => s.Seen.SessionId == session.Id).Seen.Pod != PodState.None)
            await Task.Delay(50);
    }
}

public sealed class ImageTests
{
    [Fact]
    public async Task An_outdated_pod_falls_asleep_sooner_and_a_full_cluster_is_shown()
    {
        await using var system = await Shared.InstallAsync(
            withRunners: true, new Dictionary<string, string> { ["IdleTimeOutdated"] = "00:00:01" });
        var session = await system.NewSessionAsync();
        await system.EndOfAsync(session, session.FirstPrompt);
        await Task.Delay(1500);
        Assert.Equal(SessionState.Ready, (await session.InfoAsync()).State);

        system.Cluster.HasNewImage = true;
        await system.UntilStateAsync(session, SessionState.Asleep);

        system.Cluster.HasNewImage = false;
        system.Cluster.IsFull = true;
        var prompt = await session.PromptAsync("model");
        await system.UntilStateAsync(session, SessionState.CantStart);
        Assert.Equal(PodProblem.NoRoom, (await session.InfoAsync()).Problem);
        Assert.Equal(prompt.Id, (await session.InfoAsync()).Waiting!.Single().Id);
    }
}
