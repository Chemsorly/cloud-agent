using CloudAgent.Contracts;
using CloudAgent.TestHost;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CloudAgent.System.Tests;

/// <summary>Nobody has a login, and sessions fall asleep after two seconds.</summary>
public sealed class WithoutLogin() : Fixture(withRunners: true, new Dictionary<string, string>
{
    ["Logins:claude:CLAUDE_CODE_OAUTH_TOKEN"] = "", ["IdleTime"] = "00:00:02"
});

public sealed class AgentLoginTests(Sleepy fixture) : PageTests, IClassFixture<Sleepy>
{
    private readonly Installation _system = fixture.System;

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_login_of_ones_own_counts_from_the_next_start_until_it_is_removed(bool phone)
    {
        var session = await _system.NewSessionAsync("logins");
        async Task<string> LoginsOfAsync(Prompt prompt) =>
            string.Concat(Steps.Text(Steps.Turn(await _system.EndOfAsync(session, prompt), prompt)).Reverse());
        const string installation = "CLAUDE_CODE_OAUTH_TOKEN=token-of-the-agent-0123456789";
        Assert.Equal(installation, await LoginsOfAsync(session.FirstPrompt));

        var page = await OpenPageAsync($"{_system.Address}/settings", session.User, phone: phone);
        await Expect(page.GetByText("Sessions use the installation's login", new() { Exact = true })).ToBeVisibleAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Add a login for Claude" }).ClickAsync();
        var dialog = page.GetByRole(AriaRole.Dialog);
        await Expect(dialog.GetByText("claude setup-token")).ToBeVisibleAsync();
        await dialog.GetByLabel("Kind").SelectOptionAsync("API key");
        await dialog.GetByLabel("Key", new() { Exact = true }).FillAsync("own-key-of-somebody");
        await page.ScreenshotAsync(new() { Path = Pictures.PathOf($"app-login-{(phone ? "phone" : "desktop")}") });
        await dialog.GetByText("Save").ClickAsync();
        await Expect(page.GetByText("API key, yours since")).ToBeVisibleAsync();
        await page.ScreenshotAsync(new() { Path = Pictures.PathOf($"app-logins-{(phone ? "phone" : "desktop")}") });
        Assert.DoesNotContain("own-key", await page.ContentAsync());

        // With its own one, a session has nothing of the other one. Its drive is the same as before.
        await _system.UntilStateAsync(session, SessionState.Asleep);
        Assert.Equal("ANTHROPIC_API_KEY=own-key-of-somebody", await LoginsOfAsync(await session.PromptAsync("logins")));
        foreach (var file in Directory.EnumerateFiles(_system.Cluster.DriveOf(session.Id), "*", SearchOption.AllDirectories))
            Assert.DoesNotContain("token-of-the-agent", await File.ReadAllTextAsync(file));

        await page.GotoAsync($"{_system.Address}/s/{session.Id}");
        await page.GetByLabel("More").ClickAsync();
        await Expect(page.Locator(".pop")).ToContainTextAsync("Yours");
        await page.ScreenshotAsync(new() { Path = Pictures.PathOf($"app-login-of-session-{(phone ? "phone" : "desktop")}") });
        await page.Locator(".pop").GetByText("Login", new() { Exact = true }).ClickAsync();

        await page.GetByRole(AriaRole.Button, new() { Name = "Remove your login for Claude" }).ClickAsync();
        await Expect(page.GetByText("Sessions use the installation's login", new() { Exact = true })).ToBeVisibleAsync();
        await _system.UntilStateAsync(session, SessionState.Asleep);
        Assert.Equal(installation, await LoginsOfAsync(await session.PromptAsync("logins")));
    }
}

public sealed class NoLoginTests(WithoutLogin fixture) : PageTests, IClassFixture<WithoutLogin>
{
    private readonly Installation _system = fixture.System;

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_missing_login_is_said_before_anything_is_started(bool phone)
    {
        var user = $"user-{Guid.NewGuid():N}";
        var page = await OpenPageAsync($"{_system.Address}/new", user, phone: phone);
        await Expect(page.GetByRole(AriaRole.Note)).ToContainTextAsync("There is no login for Claude");
        await page.GetByLabel("Task").FillAsync("model");
        await page.GetByRole(AriaRole.Button, new() { Name = "Start" }).ClickAsync();
        await Expect(page.GetByText("The session was not started")).ToBeVisibleAsync();
        await page.ScreenshotAsync(new() { Path = Pictures.PathOf($"app-no-login-{(phone ? "phone" : "desktop")}") });

        async Task AddAsync()
        {
            await page.GetByText("Add yours in the settings").First.ClickAsync();
            await page.GetByRole(AriaRole.Button, new() { Name = "Add a login for Claude" }).ClickAsync();
            await page.GetByLabel("Token").FillAsync("own-token-of-somebody");
            await page.GetByRole(AriaRole.Dialog).GetByText("Save").ClickAsync();
            await Expect(page.GetByText("Subscription, yours since")).ToBeVisibleAsync();
        }

        await AddAsync();
        await page.GotoAsync($"{_system.Address}/new");
        // What was typed is still there.
        await Expect(page.GetByLabel("Task")).ToHaveValueAsync("model");
        await page.GetByRole(AriaRole.Button, new() { Name = "Start" }).ClickAsync();
        await Expect(page.Locator(".say")).ToHaveTextAsync(["small low"]);
        var address = page.Url;

        // The session is still there without its login, and says why it can't go on.
        await page.GotoAsync($"{_system.Address}/settings");
        await page.GetByRole(AriaRole.Button, new() { Name = "Remove your login for Claude" }).ClickAsync();
        await Expect(page.GetByText("No login, so its sessions can't start")).ToBeVisibleAsync();
        await page.GotoAsync(address);
        await Expect(page.GetByRole(AriaRole.Note)).ToContainTextAsync("There is no login for Claude");
        await page.GetByLabel("Message").FillAsync("model");
        await page.GetByRole(AriaRole.Button, new() { Name = "Send" }).ClickAsync();
        await Expect(page.GetByText("There is no login for this agent.")).ToBeVisibleAsync();
        await page.ScreenshotAsync(new() { Path = Pictures.PathOf($"app-no-login-session-{(phone ? "phone" : "desktop")}") });
        await page.GotoAsync($"{address}?files=/");
        await page.GetByText("Wake up and show files").ClickAsync();
        await Expect(page.Locator(".files").GetByRole(AriaRole.Alert)).ToContainTextAsync("There is no login for this agent.");

        await page.GotoAsync(address);
        await AddAsync();
        await page.GotoAsync(address);
        await Expect(page.GetByLabel("Message")).ToHaveValueAsync("model");
        await page.GetByRole(AriaRole.Button, new() { Name = "Send" }).ClickAsync();
        await Expect(page.Locator(".say")).ToHaveTextAsync(["small low", "small low"]);
    }
}
