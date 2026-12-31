using CloudAgent.Contracts;
using CloudAgent.TestHost;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CloudAgent.System.Tests;

public sealed class SettingsTests(WithoutRunners fixture) : IClassFixture<WithoutRunners>
{
    private readonly CloudAgent.TestHost.Installation _system = fixture.System;

    [Theory, InlineData(false), InlineData(true)]
    public async Task Instructions_servers_and_variables_reach_the_next_start(bool phone)
    {
        var session = await _system.NewSessionAsync();
        var page = await (await Shared.Browsers).OpenAsync($"{_system.Address}/", session.User, phone: phone);
        await page.GetByRole(AriaRole.Link, new() { Name = "Settings" }).ClickAsync();
        await page.GetByLabel("Instructions").FillAsync("Answer in short sentences.");
        await page.GetByText("Save instructions").ClickAsync();
        await Expect(page.GetByText("Save instructions")).ToBeDisabledAsync();

        var dialog = page.GetByRole(AriaRole.Dialog);
        await page.GetByText("Add variable").ClickAsync();
        await dialog.GetByLabel("Name").FillAsync("GH TOKEN");
        await dialog.GetByLabel("Value").FillAsync("first-value");
        await dialog.GetByText("Save").ClickAsync();
        await Expect(dialog.GetByRole(AriaRole.Alert)).ToContainTextAsync("can't be the name of a variable");
        await dialog.GetByLabel("Name").FillAsync("GH_TOKEN");
        await dialog.GetByText("Save").ClickAsync();
        await Expect(page.GetByText("not shown again")).ToBeVisibleAsync();
        await page.GetByRole(AriaRole.Button, new() { Name = "Replace GH_TOKEN" }).ClickAsync();
        await dialog.GetByLabel("Value").FillAsync("second-value");
        await dialog.GetByText("Save").ClickAsync();
        await Expect(dialog).ToHaveCountAsync(0);

        await page.GetByText("Add server").ClickAsync();
        await dialog.GetByLabel("Name", new() { Exact = true }).FillAsync("github");
        await dialog.GetByRole(AriaRole.Textbox, new() { Name = "Address" }).FillAsync("https://example.com/mcp");
        await dialog.GetByText("Add header").ClickAsync();
        await dialog.GetByLabel("Name of the value").FillAsync("Authorization");
        await dialog.GetByLabel("Value", new() { Exact = true }).FillAsync("Bearer abc");
        await page.ScreenshotAsync(new() { Path = Pictures.PathOf($"app-server-{(phone ? "phone" : "desktop")}") });
        await dialog.GetByText("Save").ClickAsync();
        await Expect(dialog).ToHaveCountAsync(0);

        // Another address, and the header stays although nobody types it again.
        await page.GetByRole(AriaRole.Button, new() { Name = "Change github" }).ClickAsync();
        await dialog.GetByRole(AriaRole.Textbox, new() { Name = "Address" }).FillAsync("https://example.com/other");
        await dialog.GetByText("Save").ClickAsync();
        await Expect(page.GetByText("https://example.com/other")).ToBeVisibleAsync();

        await page.ReloadAsync();
        await Expect(page.GetByLabel("Instructions")).ToHaveValueAsync("Answer in short sentences.");
        await page.ScreenshotAsync(new() { Path = Pictures.PathOf($"app-settings-{(phone ? "phone" : "desktop")}") });
        Assert.DoesNotContain("second-value", await page.ContentAsync());

        var settings = (await session.StartRunnerAsync()).Settings!;
        Assert.Equal(("Answer in short sentences.", "second-value"), (settings.Instructions, settings.Variables.Single().Value));
        var server = settings.Servers.Single();
        Assert.Equal(("https://example.com/other", "Bearer abc"), (server.Target, server.Values!.Single().Value));

        await page.GetByRole(AriaRole.Button, new() { Name = "Remove GH_TOKEN" }).ClickAsync();
        await Expect(page.GetByText("not shown again")).ToHaveCountAsync(0);
        Assert.Empty((await session.StartRunnerAsync()).Settings!.Variables);
    }
}
