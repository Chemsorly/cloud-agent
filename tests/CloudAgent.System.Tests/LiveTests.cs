using CloudAgent.Contracts;
using CloudAgent.TestHost;
using Microsoft.Playwright;
using static CloudAgent.TestHost.TestSession;
using static Microsoft.Playwright.Assertions;

namespace CloudAgent.System.Tests;

public sealed class LiveTests(WithoutRunners fixture) : IClassFixture<WithoutRunners>
{
    private readonly Installation _system = fixture.System;

    private async Task<IPage> OpenAsync(TestSession session, string browser = "chromium", bool phone = false) =>
        await (await Shared.Browsers).OpenAsync($"{_system.Address}/s/{session.Id}", session.User, browser, phone);

    private static Entry Draft(EventData data) => new(1, data.Type, data.ToJson());

    [Theory, InlineData("chromium", false), InlineData("chromium", true), InlineData("webkit", false), InlineData("webkit", true)]
    public async Task Two_devices_show_the_same_also_in_the_middle_of_an_answer(string browser, bool phone)
    {
        var session = await _system.NewSessionAsync();
        var first = await OpenAsync(session, browser, phone);
        await session.BeginTurnAsync();
        await session.SendAsync(session.Batch() with { Draft = [Draft(new AgentText("m1", "Half an"))] });
        await Expect(first.Locator("main .text")).ToHaveTextAsync("Half an");

        var second = await OpenAsync(session);
        await Expect(second.Locator("main .text")).ToHaveTextAsync("Half an");

        await session.SendAsync(session.Batch(Event(1, new AgentText("m1", "Half an answer, now whole")), Event(1, new TurnEnded(TurnEnd.Done))));
        foreach (var page in new[] { first, second })
        {
            await Expect(page.Locator("main .text")).ToHaveTextAsync("Half an answer, now whole");
            await Expect(page.Locator("main p")).ToHaveCountAsync(3);
            await Expect(page.GetByRole(AriaRole.Status)).ToHaveTextAsync("Ready");
        }
    }

    [Fact]
    public async Task Replacing_all_replicas_one_after_the_other_loses_and_doubles_nothing()
    {
        var session = await _system.NewSessionAsync();
        await session.BeginTurnAsync();
        var pages = await Task.WhenAll(OpenAsync(session), OpenAsync(session, "webkit"));
        foreach (var page in pages)
            await Expect(page.GetByRole(AriaRole.Status)).ToHaveTextAsync("Working");
        var number = 0;
        foreach (var replica in _system.Replicas.ToArray())
        {
            await session.SendAsync(Event(1, new AgentText($"m{++number}", $"before {number}")));
            await _system.ReplaceAsync(replica);
            session.Connect(_system.Replicas[0], _system.Replicas[1]);
            await session.SendAsync(Event(1, new AgentText($"m{++number}", $"after {number}")));
        }

        foreach (var page in pages)
            await Expect(page.Locator("main .text")).ToHaveTextAsync(["before 1", "after 2", "before 3", "after 4"]);
    }

    [Fact]
    public async Task A_page_that_was_offline_catches_up()
    {
        var session = await _system.NewSessionAsync();
        var page = await OpenAsync(session);
        await Expect(page.GetByRole(AriaRole.Status)).ToHaveTextAsync("Ready");

        await page.Context.SetOfflineAsync(true);
        await session.BeginTurnAsync();
        await session.SendAsync(Event(1, new AgentText("m1", "while you were away")));
        await page.Context.SetOfflineAsync(false);

        await Expect(page.Locator("main .text")).ToHaveTextAsync("while you were away");
    }

    [Fact]
    public async Task A_prompt_from_the_page_waits_and_then_runs()
    {
        var session = await _system.NewSessionAsync();
        await session.BeginTurnAsync();
        var page = await OpenAsync(session);

        await page.GetByLabel("Message").FillAsync("And then?");
        await page.GetByLabel("Message").PressAsync("Enter");
        await Expect(page.Locator(".waiting")).ToHaveTextAsync("And then?");

        var prompt = (await session.InboxAsync()).Single().Prompt!;
        await session.SendAsync(Event(1, new TurnEnded(TurnEnd.Done)), Event(2, new TurnStarted(prompt)));
        await Expect(page.Locator(".waiting")).ToHaveCountAsync(0);
        await Expect(page.Locator("main p").Last).ToHaveTextAsync("And then?");
    }

    [Fact]
    public async Task A_session_can_be_started_from_the_list()
    {
        var page = await (await Shared.Browsers).OpenAsync(_system.Address, $"user-{Guid.NewGuid():N}");
        await page.GetByLabel("Task").FillAsync("Look around");
        await page.GetByRole(AriaRole.Button, new() { Name = "Start" }).ClickAsync();

        await Expect(page.Locator(".waiting")).ToHaveTextAsync("Look around");
        await Expect(page.GetByRole(AriaRole.Status)).ToHaveTextAsync("Starting");
        await page.GetByText("All sessions").ClickAsync();
        await Expect(page.GetByRole(AriaRole.Listitem)).ToHaveCountAsync(1);
    }
}
