using System.Net;
using CloudAgent.Contracts;
using CloudAgent.TestHost;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CloudAgent.System.Tests;

/// <summary>With a real login server. The login ends 25 seconds after its last use.</summary>
public sealed class LoginTests(LoginServer server) : IClassFixture<LoginServer>
{
    private readonly CloudAgent.TestHost.Installation _system = server.System;

    /// <summary>Somebody who isn't signed in and opens a page.</summary>
    private async Task<IPage> OpenAsync(string path, string user)
    {
        var page = await (await Shared.Browsers).OpenAsync($"{_system.Address}{path}", null);
        await page.GetByLabel("Username or email").FillAsync(user);
        await page.GetByLabel("Password", new() { Exact = true }).FillAsync(user);
        await page.GetByRole(AriaRole.Button, new() { Name = "Sign In" }).ClickAsync();
        return page;
    }

    [Fact]
    public async Task Somebody_signs_in_and_stays_signed_in_on_every_replica()
    {
        var page = await OpenAsync("/new?from=somewhere", "alice");
        await Expect(page).ToHaveURLAsync($"{_system.Address}/new?from=somewhere");
        await page.GetByLabel("Task").FillAsync("Look around");
        await page.GetByRole(AriaRole.Button, new() { Name = "Start" }).ClickAsync();
        await Expect(page.Locator(".me.wait .own")).ToHaveTextAsync("Look around");

        // Both replicas are new, and neither has seen this browser before.
        foreach (var replica in _system.Replicas.ToArray())
            await _system.ReplaceAsync(replica);
        var logins = 0;
        page.Request += (_, request) => logins += request.Url.Contains("/login") ? 1 : 0;
        await page.ReloadAsync();
        await Expect(page.Locator(".me.wait .own")).ToHaveTextAsync("Look around");
        Assert.Equal(0, logins);

        var cookie = (await page.Context.CookiesAsync()).Single(c => c.Name == "__Host-cloud-agent");
        Assert.Equal((true, true, SameSiteAttribute.Strict), (cookie.HttpOnly, cookie.Secure, cookie.SameSite));
    }

    [Fact]
    public async Task The_page_signs_in_again_when_the_login_has_ended_and_keeps_the_text()
    {
        var page = await OpenAsync("/new", "alice");
        await page.GetByLabel("Task").FillAsync("Half a thought");
        // Only the open list uses the login. It ends with it, and the login server still knows the browser.
        await page.WaitForRequestAsync(r => r.Url.Contains("/login?to="), new() { Timeout = 60_000 });
        await Expect(page).ToHaveURLAsync($"{_system.Address}/new");
        await Expect(page.GetByLabel("Task")).ToHaveValueAsync("Half a thought");
        await Expect(page.GetByText("No sessions yet").Or(page.GetByRole(AriaRole.Listitem)).First).ToBeVisibleAsync();
    }

    [Fact]
    public async Task A_browser_that_refuses_the_cookie_does_not_go_round_in_circles()
    {
        var page = await OpenAsync("/new", "alice");
        await Expect(page.GetByLabel("Task")).ToBeVisibleAsync();
        await page.Context.RouteAsync("**/api/**", route => route.FulfillAsync(new() { Status = 401 }));
        await page.ReloadAsync();
        // Once to the login server and back, and the app starts twice.
        await Expect(page.GetByText("You are not signed in any more")).ToBeVisibleAsync(new() { Timeout = 60_000 });
        await Expect(page).ToHaveURLAsync($"{_system.Address}/new");
    }

    [Fact]
    public async Task Without_the_group_there_is_a_clear_page_and_no_access()
    {
        var page = await OpenAsync("/", "bob");
        await Expect(page.GetByText("You have no access")).ToBeVisibleAsync();
        Assert.Equal(401, (await page.APIRequest.GetAsync($"{_system.Address}{Routes.Sessions}")).Status);

        await page.GetByText("Sign in with another account").ClickAsync();
        await Expect(page.GetByLabel("Password", new() { Exact = true })).ToBeVisibleAsync();
    }

    [Fact]
    public async Task Files_go_up_and_down_with_the_login_of_the_browser()
    {
        var page = await OpenAsync("/new", "alice");
        await page.GetByLabel("Attach files").SetInputFilesAsync(new FilePayload { Name = "notes.txt", MimeType = "text/plain", Buffer = "one"u8.ToArray() });
        await page.GetByRole(AriaRole.Button, new() { Name = "Start" }).ClickAsync();
        var download = await page.RunAndWaitForDownloadAsync(() => page.Locator(".me a.file").ClickAsync());
        Assert.Equal("notes.txt", download.SuggestedFilename);
        using var reader = new StreamReader(await download.CreateReadStreamAsync());
        Assert.Equal("one", await reader.ReadToEndAsync());
    }

    [Fact]
    public async Task Signing_out_ends_the_login_of_this_browser()
    {
        var page = await OpenAsync("/settings", "alice");
        await page.GetByRole(AriaRole.Button, new() { Name = "Sign out" }).ClickAsync();
        await Expect(page.GetByText("You are signed out")).ToBeVisibleAsync(new() { Timeout = 60_000 });
        Assert.Equal(401, (await page.APIRequest.GetAsync($"{_system.Address}{Routes.Sessions}")).Status);

        // The login server still knows the browser, and has to ask all the same.
        await page.GetByRole(AriaRole.Link, new() { Name = "Sign in" }).ClickAsync();
        await Expect(page.GetByLabel("Password", new() { Exact = true })).ToBeVisibleAsync();
    }

    [Theory, InlineData("//example.com"), InlineData("/\\example.com"), InlineData("https://example.com"), InlineData("")]
    public async Task The_login_never_leads_to_another_site(string to)
    {
        var page = await OpenAsync($"{Routes.Login}?to={Uri.EscapeDataString(to)}", "alice");
        await Expect(page).ToHaveURLAsync($"{_system.Address}/");
    }

    /// <summary>The login server knows only the first address, exactly as a guide would have it entered.</summary>
    [Theory, InlineData("https://agents.example.com", "/protocol/openid-connect/auth"), InlineData("https://unknown.example.com", "/no-access?failed=true")]
    public async Task The_login_server_gets_the_public_address_as_it_is_written(string address, string leadsTo)
    {
        await using var replica = new Replica(_system.Postgres, new Dictionary<string, string>(server.Settings) { ["PublicAddress"] = address });
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
        var answer = await client.GetAsync($"http://localhost:{replica.PublicPort}{Routes.Login}");
        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        Assert.Contains(leadsTo, answer.Headers.Location!.ToString());
    }

    [Fact]
    public async Task A_failed_way_back_from_the_login_is_explained()
    {
        var page = await (await Shared.Browsers).OpenAsync($"{_system.Address}/signin-oidc?code=made-up&state=made-up", null);
        await Expect(page.GetByText("Signing in didn't work")).ToBeVisibleAsync();
    }
}
