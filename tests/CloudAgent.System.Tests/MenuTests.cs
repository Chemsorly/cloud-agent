using CloudAgent.Contracts;
using CloudAgent.TestHost;
using Microsoft.Playwright;
using static CloudAgent.TestHost.TestSession;
using static Microsoft.Playwright.Assertions;

namespace CloudAgent.System.Tests;

/// <summary>Starting with a machine and a model, and what the menu of a session does.</summary>
public sealed class MenuTests(WithoutRunners fixture) : PageTests, IClassFixture<WithoutRunners>
{
    private readonly Installation _system = fixture.System;

    private async Task<IPage> OpenAsync(string user, string path = "", bool phone = false) =>
        await OpenPageAsync($"{_system.Address}/{path}", user, phone: phone);

    private static async Task PickAsync(IPage page, string item)
    {
        await page.GetByRole(AriaRole.Button, new() { Name = "More" }).ClickAsync();
        await page.Locator(".pop").GetByText(item, new() { Exact = true }).ClickAsync();
    }

    private static async Task<(string Name, string Text)> DownloadAsync(IPage page, Func<Task> action)
    {
        var download = await page.RunAndWaitForDownloadAsync(action);
        using var reader = new StreamReader(await download.CreateReadStreamAsync());
        return (download.SuggestedFilename, await reader.ReadToEndAsync());
    }

    [Fact]
    public async Task A_new_session_gets_the_chosen_machine_and_model()
    {
        var before = await _system.NewSessionAsync();
        await before.SendAsync(
            Event(null, new Account(LoginState.Valid, Models: [new AgentOption("opus", "Opus"), new AgentOption("haiku", "Haiku")],
                Efforts: [new AgentOption("low", "Low"), new AgentOption("high", "High")])),
            Event(null, new SessionChanged(Model: "opus", Effort: "high")));

        var page = await OpenAsync(before.User);
        // What was used last is the default.
        await Expect(page.GetByLabel("Model")).ToHaveValueAsync("opus");
        await Expect(page.GetByLabel("Effort")).ToHaveValueAsync("high");
        await page.GetByLabel("Model").SelectOptionAsync("haiku");

        await page.GetByLabel("Task").FillAsync("Look around");
        await page.GetByText("Machine:").ClickAsync();
        var memory = page.GetByRole(AriaRole.Group, new() { Name = "Memory in GB" }).GetByLabel("At most");
        await memory.FillAsync("100");
        await memory.BlurAsync();
        await Expect(page.GetByRole(AriaRole.Alert)).ToHaveTextAsync("At most 8 GB memory are possible.");
        await page.GetByRole(AriaRole.Button, new() { Name = "Start" }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Note)).ToContainTextAsync("At most 8 GB memory are possible.");

        await memory.FillAsync("6.5");
        await page.GetByLabel("Processor").SelectOptionAsync("arm64");
        await page.GetByLabel("Allow sudo").CheckAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Start" }).ClickAsync();
        await Expect(page.Locator(".me.wait .own")).ToHaveTextAsync("Look around");

        var id = Guid.Parse(page.Url[^36..]);
        var session = (await before.SessionsAsync()).Single(s => s.Id == id);
        Assert.Equal(new Machine(0.25m, 2, 1024, 6656, 5, Root: true, "arm64"), session.Machine);
        Assert.Equal(new ModelChoice("haiku", "high"), session.Model);
    }

    [Fact]
    public async Task The_model_can_be_changed_later()
    {
        var session = await _system.NewSessionAsync();
        await session.SendAsync(
            Event(null, new Account(LoginState.Valid, Models: [new AgentOption("opus", "Opus"), new AgentOption("haiku", "Haiku")])),
            Event(null, new SessionChanged(Model: "opus")));
        var page = await OpenAsync(session.User, $"s/{session.Id}");
        await page.GetByLabel("Model").SelectOptionAsync("haiku");
        await Steps.UntilAsync(async () => (await session.InboxAsync()).Any(i => i.Model?.Model == "haiku"));
        await Expect(page.GetByLabel("Model")).ToHaveValueAsync("haiku");
    }

    [Fact]
    public async Task Limits_are_shown_with_their_age_and_reset()
    {
        var session = await _system.NewSessionAsync();
        // A login of their own for both: the limits of the installation are the same for everybody else here.
        await session.StoreLoginAsync("own-key");
        await session.StartRunnerAsync();
        await session.BeginTurnAsync();
        var page = await OpenAsync(session.User, $"s/{session.Id}");
        var limits = page.GetByLabel("Limits of the subscriptions");
        await Expect(limits).ToContainTextAsync("Known after the first session");

        var now = DateTimeOffset.UtcNow;
        await session.SendAsync(Event(null, new Account(LoginState.Valid,
            [new AccountLimit("five_hour", "Session", 42, now.AddHours(2)), new AccountLimit("seven_day", "Week", 18, now.AddDays(3))])));
        await Expect(limits).ToContainTextAsync("42 %");
        await Expect(limits).ToContainTextAsync("7 days");
        await Expect(limits).Not.ToContainTextAsync("As of");
        await page.ScreenshotAsync(new() { Path = Pictures.PathOf("app-limits") });

        // Used up: the note in the chat says until when.
        await session.SendAsync(
            Event(null, new Account(LoginState.Valid, [new AccountLimit("five_hour", "Session", 100, now.AddHours(2)), new AccountLimit("seven_day", "Week", 30, now.AddDays(3))])),
            Event(1, new TurnEnded(TurnEnd.LimitReached, "You have hit your limit")));
        await Expect(page.GetByRole(AriaRole.Note)).ToContainTextAsync("It can be used again:");

        var other = await _system.NewSessionAsync();
        await other.StoreLoginAsync("own-key");
        await other.StartRunnerAsync();
        await other.SendAsync(Event(null, new Account(LoginState.Valid,
            [new AccountLimit("five_hour", "Session", 42, now.AddHours(-1)), new AccountLimit("seven_day", "Week", 18, now.AddDays(3))])) with { Time = now.AddHours(-3) });
        page = await OpenAsync(other.User, $"s/{other.Id}");
        limits = page.GetByLabel("Limits of the subscriptions");
        await Expect(limits).ToContainTextAsync("As of");
        await Expect(limits).ToContainTextAsync("was reset");
        await Expect(limits).Not.ToContainTextAsync("42 %");
    }

    [Fact]
    public async Task A_full_drive_is_said_in_the_chat()
    {
        var session = await _system.NewSessionAsync();
        await session.SendAsync(Event(null, new DriveUsed(89)));
        var page = await OpenAsync(session.User, $"s/{session.Id}");
        await Expect(page.GetByLabel("Message")).ToBeVisibleAsync();
        await Expect(page.GetByRole(AriaRole.Note)).ToHaveCountAsync(0);
        await session.SendAsync(Event(null, new DriveUsed(93)));
        await Expect(page.GetByRole(AriaRole.Note)).ToContainTextAsync("The drive is 93 % full");
        await page.GetByRole(AriaRole.Button, new() { Name = "Make it larger" }).ClickAsync();
        await Expect(page.GetByLabel("Drive in GB")).ToBeVisibleAsync();
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_session_is_renamed_gets_another_machine_and_is_deleted(bool phone)
    {
        var session = await _system.NewSessionAsync("Sort the invoices");
        var page = await OpenAsync(session.User, $"s/{session.Id}", phone);
        await PickAsync(page, "Rename");
        await page.GetByRole(AriaRole.Textbox, new() { Name = "Name" }).FillAsync("Invoices");
        await page.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Dialog)).ToHaveCountAsync(0);
        await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Invoices" })).ToBeVisibleAsync();

        await page.GetByRole(AriaRole.Button, new() { Name = "More" }).ClickAsync();
        await page.ScreenshotAsync(new() { Path = Pictures.PathOf($"app-menu-{(phone ? "phone" : "desktop")}") });
        await page.Locator(".pop").GetByText("Machine", new() { Exact = true }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Button, new() { Name = "Save" })).ToBeDisabledAsync();
        await page.GetByLabel("Drive in GB").FillAsync("10");
        await page.GetByLabel("Drive in GB").BlurAsync();
        await page.ScreenshotAsync(new() { Path = Pictures.PathOf($"app-machine-{(phone ? "phone" : "desktop")}") });
        await page.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Dialog)).ToHaveCountAsync(0);
        Assert.Equal(10, (await session.InfoAsync()).Machine.DriveGi);

        // Escape is a no.
        await PickAsync(page, "Delete");
        await Expect(page.GetByRole(AriaRole.Dialog)).ToBeVisibleAsync();
        await page.Keyboard.PressAsync("Escape");
        await Expect(page.GetByRole(AriaRole.Dialog)).ToHaveCountAsync(0);
        await PickAsync(page, "Delete");
        await page.GetByRole(AriaRole.Dialog).GetByRole(AriaRole.Button, new() { Name = "Delete" }).ClickAsync();
        await Expect(page.GetByText("No sessions yet")).ToBeVisibleAsync();
        Assert.Empty(await session.SessionsAsync());
    }

    [Fact]
    public async Task The_whole_chat_can_be_saved_also_what_was_never_on_the_screen()
    {
        var session = await _system.NewSessionAsync("Sort / the \"invoices\"");
        await session.BeginTurnAsync();
        for (var i = 0; i < 4; i++)
            await session.SendAsync([.. Enumerable.Range(i * 200, 200).Select(n => Event(1, new AgentText($"m{n}", $"Text {n}.")))]);
        var page = await OpenAsync(session.User, $"s/{session.Id}");

        var (name, text) = await DownloadAsync(page, () => PickAsync(page, "Export chat"));
        Assert.Equal("Sort-the-invoices-chat.md", name);
        Assert.StartsWith("# Sort / the \"invoices\"\n\n## You, ", text);
        Assert.Equal(Enumerable.Range(0, 800).Select(n => $"Text {n}."), text.Split('\n').Where(l => l.StartsWith("Text ")));
    }

    [Fact]
    public async Task The_agent_writes_a_summary_that_can_be_saved()
    {
        var session = await _system.NewSessionAsync("Sort the invoices");
        await session.BeginTurnAsync();
        await session.SendAsync(Event(1, new AgentText("m1", "Sorted.")), Event(1, new TurnEnded(TurnEnd.Done)));
        var page = await OpenAsync(session.User, $"s/{session.Id}");
        await PickAsync(page, "Export summary");
        await Expect(page.Locator(".me.wait")).ToContainTextAsync("Write a handover of this session");

        var prompt = (await session.InboxAsync()).Single().Prompt!;
        await session.SendAsync(Event(2, new TurnStarted(prompt)), Event(2, new AgentText("m2", "# Invoices\n\nAll sorted.")),
            Event(2, new TurnEnded(TurnEnd.Done)));
        var (name, text) = await DownloadAsync(page, () => page.GetByText("Download the summary").ClickAsync());
        Assert.Equal(("Sort-the-invoices-summary.md", "# Invoices\n\nAll sorted.\n"), (name, text));
    }
}
