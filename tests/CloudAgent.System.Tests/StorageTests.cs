using CloudAgent.Contracts;
using CloudAgent.TestHost;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CloudAgent.System.Tests;

/// <summary>A session makes room after a second when another one waits for its files.</summary>
public sealed class Wanted() : Fixture(withRunners: true, new Dictionary<string, string>
{
    ["IdleTimeWanted"] = "00:00:01", ["CanShareStorage"] = "true"
});

public sealed class StorageTests(Wanted fixture) : PageTests, IClassFixture<Wanted>
{
    private readonly Installation _system = fixture.System;

    [Fact]
    public async Task A_new_session_finds_the_files_but_not_the_chat()
    {
        var first = await _system.NewSessionAsync("model");
        await _system.EndOfAsync(first, first.FirstPrompt);
        var drive = _system.Cluster.DriveOf(first.Id);
        await File.WriteAllTextAsync(Path.Combine(drive, "workspace", "note"), "kept");

        var page = await OpenPageAsync($"{_system.Address}/s/{first.Id}", first.User);
        await page.GetByRole(AriaRole.Button, new() { Name = "More" }).ClickAsync();
        await page.Locator(".pop").GetByText("New session in this workspace").ClickAsync();
        await Expect(page.GetByRole(AriaRole.Combobox, new() { Name = "Workspace", Exact = true })).ToHaveValueAsync("existing");
        await Expect(page.GetByRole(AriaRole.Combobox, new() { Name = "Existing workspace" })).ToHaveValueAsync($"{first.Id}");
        await page.ScreenshotAsync(new() { Path = Pictures.PathOf("app-new-with-files") });
        await page.GetByLabel("Task").FillAsync("setup");
        await page.GetByRole(AriaRole.Button, new() { Name = "Start" }).ClickAsync();
        await page.WaitForURLAsync("**/s/*");
        var id = Guid.Parse(page.Url[^36..]);
        Assert.NotEqual(first.Id, id);
        await Expect(page.GetByText("Awake")).ToBeVisibleAsync(new() { Timeout = 60_000 });

        var folder = Path.Combine(drive, "sessions", $"{id}");
        Assert.False(_system.Cluster.HasDrive(id));
        // It is awake a moment before its agent has started.
        var (log, messages) = (Path.Combine(folder, ".cloud-agent", "acp.jsonl"), "");
        await Steps.UntilAsync(async () =>
            File.Exists(log) && (messages = await File.ReadAllTextAsync(log)).Contains("session/"));
        Assert.Contains("session/new", messages);
        Assert.DoesNotContain("session/load", messages);
        Assert.Contains("files of an earlier session",
            await File.ReadAllTextAsync(Path.Combine(folder, "home", ".claude", "rules", "cloud-agent-machine.md")));
        Assert.DoesNotContain("files of an earlier session",
            await File.ReadAllTextAsync(Path.Combine(drive, "home", ".claude", "rules", "cloud-agent-machine.md")));
        await page.GetByRole(AriaRole.Link, new() { Name = "Files", Exact = true }).ClickAsync();
        await Expect(page.GetByText("note", new() { Exact = true })).ToBeVisibleAsync();

        // The old one goes on where it was.
        await _system.EndOfAsync(first, await first.PromptAsync("model"));
        Assert.Contains("session/load", await File.ReadAllTextAsync(Path.Combine(drive, ".cloud-agent", "acp.jsonl")));
        Assert.Empty(_system.Cluster.Collisions);
    }

    [Fact]
    public async Task Sessions_with_the_same_files_take_turns_and_no_prompt_is_lost()
    {
        var first = await _system.NewSessionAsync();
        var sessions = new List<TestSession> { first };
        for (var i = 0; i < 2; i++)
            sessions.Add(await _system.NewSessionAsync(user: first.User, storage: first.Id));

        // Also at the moment in which a session is put to sleep for another.
        await Task.WhenAll(sessions.Select(async (session, i) =>
        {
            await _system.EndOfAsync(session, session.FirstPrompt);
            for (var n = 0; n < 2; n++)
            {
                await Task.Delay(900 + i * 70 + n * 60);
                var log = await _system.EndOfAsync(session, await session.PromptAsync("model"));
                Assert.All(log.OfType<TurnEnded>(), t => Assert.Equal(TurnEnd.Done, t.Reason));
            }
        }));
        Assert.Empty(_system.Cluster.Collisions);
    }

    [Fact]
    public async Task The_chat_says_who_has_the_files_and_the_page_shows_them()
    {
        var first = await _system.NewSessionAsync("count 2000 50");
        await _system.UntilStateAsync(first, SessionState.Working);
        var next = await _system.NewSessionAsync("model", first.User, first.Id);

        var page = await OpenPageAsync($"{_system.Address}/s/{next.Id}", first.User);
        await Expect(page.GetByRole(AriaRole.Note)).ToContainTextAsync("Another session works in this workspace");
        await Expect(page.GetByText("Waits for the other session")).ToBeVisibleAsync();
        await page.ScreenshotAsync(new() { Path = Pictures.PathOf("app-waits-for-files") });
        await page.GetByText("Open the other session").ClickAsync();
        await page.WaitForURLAsync($"**/s/{first.Id}");

        await page.GetByRole(AriaRole.Link, new() { Name = "Workspaces" }).ClickAsync();
        var item = page.Locator(".items li");
        await Expect(item).ToHaveCountAsync(1);
        await Expect(item.GetByRole(AriaRole.Link).Filter(new() { HasText = "model" })).ToBeVisibleAsync();
        await Expect(item.GetByRole(AriaRole.Button, new() { Name = "Delete" })).ToHaveCountAsync(0);
        await item.GetByRole(AriaRole.Button, new() { Name = "Rename" }).ClickAsync();
        await page.GetByRole(AriaRole.Textbox, new() { Name = "Name" }).FillAsync("Numbers");
        await page.GetByRole(AriaRole.Button, new() { Name = "Save" }).ClickAsync();
        await Expect(item.GetByText("Numbers")).ToBeVisibleAsync();
        await page.ScreenshotAsync(new() { Path = Pictures.PathOf("app-workspaces") });

        // Deleting the one that hangs frees the files, and doesn't take them.
        await page.GotoAsync($"{_system.Address}/s/{first.Id}");
        await page.GetByRole(AriaRole.Button, new() { Name = "More" }).ClickAsync();
        await page.Locator(".pop").GetByText("Delete", new() { Exact = true }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Dialog)).ToContainTextAsync("The workspace stays");
        await page.GetByRole(AriaRole.Dialog).GetByRole(AriaRole.Button, new() { Name = "Delete" }).ClickAsync();
        await _system.EndOfAsync(next, next.FirstPrompt);
        Assert.True(_system.Cluster.HasDrive(first.Id));
        Assert.Empty(_system.Cluster.Collisions);
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task Files_are_deleted_with_their_session_or_later(bool together)
    {
        var session = await _system.NewSessionAsync("model");
        await _system.EndOfAsync(session, session.FirstPrompt);
        var page = await OpenPageAsync($"{_system.Address}/s/{session.Id}", session.User);
        await page.GetByRole(AriaRole.Button, new() { Name = "More" }).ClickAsync();
        await page.Locator(".pop").GetByText("Delete", new() { Exact = true }).ClickAsync();
        if (together)
            await page.GetByLabel("Delete its workspace too").CheckAsync();
        await page.ScreenshotAsync(new() { Path = Pictures.PathOf($"app-delete-{(together ? "files" : "chat")}") });
        await page.GetByRole(AriaRole.Dialog).GetByRole(AriaRole.Button, new() { Name = "Delete" }).ClickAsync();
        await Expect(page.GetByText("No sessions yet")).ToBeVisibleAsync();

        if (!together)
        {
            await page.GetByRole(AriaRole.Link, new() { Name = "Workspaces" }).ClickAsync();
            await Expect(page.GetByText("No session uses it")).ToBeVisibleAsync();
            Assert.True(_system.Cluster.HasDrive(session.Id));
            await page.GetByRole(AriaRole.Button, new() { Name = "Delete" }).ClickAsync();
            await page.GetByRole(AriaRole.Dialog).GetByRole(AriaRole.Button, new() { Name = "Delete" }).ClickAsync();
            await Expect(page.GetByText("No workspaces yet")).ToBeVisibleAsync();
        }
        await Steps.UntilAsync(() => Task.FromResult(!_system.Cluster.HasDrive(session.Id)));
    }

    [Fact]
    public async Task Sessions_work_at_the_same_time_when_that_was_chosen()
    {
        var user = $"user-{Guid.NewGuid():N}";
        var page = await OpenPageAsync(_system.Address, user);
        await page.GetByLabel("Task").FillAsync("count 2000 50");
        await page.GetByLabel("Several sessions can use it").CheckAsync();
        await page.ScreenshotAsync(new() { Path = Pictures.PathOf("app-new-shared"), FullPage = true });
        await page.GetByRole(AriaRole.Button, new() { Name = "Start" }).ClickAsync();
        await page.WaitForURLAsync("**/s/*");
        var first = Guid.Parse(page.Url[^36..]);
        await Expect(page.GetByText("Working", new() { Exact = true }).First).ToBeVisibleAsync(new() { Timeout = 60_000 });

        var next = await _system.NewSessionAsync("model", user, first);
        Assert.Null((await next.InfoAsync()).WaitsFor);
        await _system.EndOfAsync(next, next.FirstPrompt);
        // Nobody has to make room.
        await Task.Delay(1500);
        var sessions = await next.SessionsAsync();
        Assert.Equal((SessionState.Working, SessionState.Ready),
            (sessions.Single(s => s.Id == first).State, sessions.Single(s => s.Id == next.Id).State));

        // First whether, then which. Nothing is taken without a choice.
        await page.GotoAsync($"{_system.Address}/new");
        await page.GetByLabel("Task").FillAsync("model");
        await page.GetByRole(AriaRole.Combobox, new() { Name = "Workspace", Exact = true }).SelectOptionAsync("Existing");
        await Expect(page.GetByLabel("Several sessions can use it")).ToHaveCountAsync(0);
        await page.GetByRole(AriaRole.Button, new() { Name = "Start" }).ClickAsync();
        await Expect(page.GetByRole(AriaRole.Note)).ToContainTextAsync("Choose a workspace");
        await page.GetByRole(AriaRole.Combobox, new() { Name = "Existing workspace" }).SelectOptionAsync("count 2000 50");
        await Expect(page.GetByText("Others can work there at the same time")).ToBeVisibleAsync();
        await page.GetByRole(AriaRole.Link, new() { Name = "Workspaces" }).ClickAsync();
        await Expect(page.GetByText("for several sessions at the same time")).ToBeVisibleAsync();
    }
}
