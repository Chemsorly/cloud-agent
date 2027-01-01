using CloudAgent.Contracts;
using CloudAgent.TestHost;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CloudAgent.System.Tests;

public sealed class SettingsTests(WithoutRunners fixture) : PageTests, IClassFixture<WithoutRunners>
{
    private readonly CloudAgent.TestHost.Installation _system = fixture.System;

    [Theory, InlineData(false), InlineData(true)]
    public async Task Instructions_servers_and_variables_reach_the_next_start(bool phone)
    {
        var session = await _system.NewSessionAsync();
        var page = await OpenPageAsync($"{_system.Address}/", session.User, phone: phone);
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
        await dialog.GetByLabel("Kind").SelectOptionAsync("HTTP");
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

    [Theory, InlineData(false), InlineData(true)]
    public async Task Servers_of_every_kind_are_chosen_for_a_session(bool phone)
    {
        var old = await _system.NewSessionAsync();
        var page = await OpenPageAsync($"{_system.Address}/settings", old.User, phone: phone);
        var dialog = page.GetByRole(AriaRole.Dialog);
        var name = dialog.GetByLabel("Name", new() { Exact = true });
        var values = dialog.GetByLabel("Value", new() { Exact = true });

        // A token is pasted as it comes.
        await page.GetByText("Add server").ClickAsync();
        await name.FillAsync("github");
        await dialog.GetByLabel("Kind").SelectOptionAsync("HTTP");
        await dialog.GetByRole(AriaRole.Textbox, new() { Name = "Address" }).FillAsync("https://example.com/mcp");
        await dialog.GetByText("Add header").ClickAsync();
        await dialog.GetByLabel("Name of the value").FillAsync("Authorization");
        await dialog.GetByText("Save").ClickAsync();
        await Expect(dialog.GetByRole(AriaRole.Alert)).ToHaveTextAsync("The value of Authorization is missing.");
        await values.FillAsync("the-token-of-github");
        await dialog.GetByLabel("Also for the agent as").FillAsync("GH_TOKEN");
        await dialog.GetByLabel("What the agent should know about it").FillAsync("Ask before you push.");
        await page.ScreenshotAsync(new() { Path = Pictures.PathOf($"app-kind-http-{(phone ? "phone" : "desktop")}") });
        await dialog.GetByText("Save").ClickAsync();
        await Expect(dialog).ToHaveCountAsync(0);

        // The kind is the command, so only the package is typed. It does no harm to paste both.
        await page.GetByText("Add server").ClickAsync();
        await name.FillAsync("grafana");
        await dialog.GetByLabel("Kind").SelectOptionAsync("uvx (Python package)");
        await dialog.GetByLabel("Package and its arguments").FillAsync("uvx mcp-grafana -disable-write");
        await dialog.GetByText("Add variable").ClickAsync();
        await dialog.GetByLabel("Name of the value").FillAsync("GRAFANA_URL");
        await dialog.GetByLabel("Secret").UncheckAsync();
        await values.FillAsync("https://grafana.example.com");
        await dialog.GetByText("Add variable").ClickAsync();
        await dialog.GetByLabel("Name of the value").Last.FillAsync("GRAFANA_TOKEN");
        await values.Last.FillAsync("the-token-of-grafana");
        await page.ScreenshotAsync(new() { Path = Pictures.PathOf($"app-kind-uvx-{(phone ? "phone" : "desktop")}") });
        await dialog.GetByText("Save").ClickAsync();
        await Expect(page.GetByText("uvx mcp-grafana -disable-write")).ToBeVisibleAsync();

        // What is no secret can be read again, and another kind is another command.
        await page.GetByRole(AriaRole.Button, new() { Name = "Change grafana" }).ClickAsync();
        await Expect(dialog.GetByLabel("Package and its arguments")).ToHaveValueAsync("mcp-grafana -disable-write");
        await Expect(values.First).ToHaveValueAsync("https://grafana.example.com");
        await Expect(values.Last).ToHaveValueAsync("");
        await dialog.GetByLabel("Kind").SelectOptionAsync("npx (Node package)");
        await dialog.GetByText("Save").ClickAsync();
        await Expect(page.GetByText("npx -y mcp-grafana -disable-write")).ToBeVisibleAsync();

        var servers = (await old.StartRunnerAsync()).Settings!;
        Assert.Equal(("Bearer the-token-of-github", "Ask before you push."), (servers.Servers[0].Values!.Single().Value, servers.Servers[0].Instructions));
        Assert.Equal(("GH_TOKEN", "the-token-of-github"), (servers.Variables.Single().Name, servers.Variables.Single().Value));
        Assert.Equal(["https://grafana.example.com", "the-token-of-grafana"], servers.Servers[1].Values!.Select(v => v.Value));

        async Task<IReadOnlyList<Guid>?> StartAsync(string task)
        {
            await page.GetByLabel("Task").FillAsync(task);
            await page.GetByRole(AriaRole.Button, new() { Name = "Start" }).ClickAsync();
            await Expect(page.Locator(".me.wait .own")).ToHaveTextAsync(task);
            return (await old.SessionsAsync()).Single(s => s.Id == Guid.Parse(page.Url[^36..])).Servers;
        }

        await page.GotoAsync($"{_system.Address}/new");
        await Expect(page.GetByLabel("github")).ToBeCheckedAsync();
        await page.GetByLabel("grafana").UncheckAsync();
        await page.ScreenshotAsync(new() { Path = Pictures.PathOf($"app-new-servers-{(phone ? "phone" : "desktop")}") });
        Assert.Equal([servers.Servers[0].Id!.Value], await StartAsync("Look at the issues"));

        // What was used last is the default, and a session can have none at all.
        await page.GotoAsync($"{_system.Address}/new");
        await Expect(page.GetByLabel("grafana")).Not.ToBeCheckedAsync();
        await Expect(page.GetByLabel("github")).ToBeCheckedAsync();
        await page.GetByLabel("github").UncheckAsync();
        Assert.Empty((await StartAsync("Without servers"))!);
    }
}
