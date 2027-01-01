using System.Net;
using System.Text.Json;
using CloudAgent.Contracts;
using CloudAgent.TestHost;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CloudAgent.System.Tests;

/// <summary>With a real login server. The login ends 25 seconds after its last use.</summary>
public sealed class LoginTests(LoginServer server) : PageTests, IClassFixture<LoginServer>
{
    private readonly CloudAgent.TestHost.Installation _system = server.System;

    private static ILocator Button(IPage page) => page.GetByRole(AriaRole.Link, new() { Name = "Sign in", Exact = true });

    /// <summary>Somebody who isn't signed in and opens a page.</summary>
    private async Task<IPage> OpenAsync(string path, string user)
    {
        var page = await OpenPageAsync($"{_system.Address}{path}", null);
        if (!path.StartsWith(Routes.Login))
            await Button(page).ClickAsync();
        await SignInAsync(page, user);
        return page;
    }

    private static async Task SignInAsync(IPage page, string user)
    {
        await page.GetByLabel("Username or email").FillAsync(user);
        await page.GetByLabel("Password", new() { Exact = true }).FillAsync(user);
        await page.GetByRole(AriaRole.Button, new() { Name = "Sign In" }).ClickAsync();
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

    [Theory, InlineData("desktop", ColorScheme.Light), InlineData("phone", ColorScheme.Dark)]
    public async Task Somebody_who_is_not_signed_in_sees_only_the_way_in(string device, ColorScheme colors)
    {
        var page = await OpenPageAsync($"{_system.Address}/new", null, phone: device == "phone", colors: colors);
        await Expect(Button(page)).ToBeVisibleAsync();
        await Expect(page.GetByText("New session")).ToHaveCountAsync(0);
        await Expect(page).ToHaveURLAsync($"{_system.Address}/new");
        await page.ScreenshotAsync(new() { Path = Pictures.PathOf($"welcome-{device}") });
    }

    [Fact]
    public async Task The_page_behind_the_way_in_goes_without_an_error()
    {
        var page = await OpenPageAsync($"{_system.Address}/new", null);
        var errors = new List<string>();
        page.Console += (_, message) =>
        {
            if (message.Text.Contains("Exception"))
                errors.Add(message.Text);
        };
        // Its script comes when the page is gone already.
        var isGone = new TaskCompletionSource();
        await page.RouteAsync("**/chat*.js", async route =>
        {
            await isGone.Task;
            await route.ContinueAsync();
        });
        var script = page.WaitForRequestFinishedAsync(new() { Predicate = request => request.Url.Contains("/chat.") && request.Url.EndsWith(".js") });
        await page.ReloadAsync();
        await Expect(Button(page)).ToBeVisibleAsync();
        isGone.SetResult();
        await script;
        await Task.Delay(500);

        Assert.Empty(errors);
    }

    [Fact]
    public async Task When_the_login_has_ended_the_page_says_so_and_keeps_the_text()
    {
        var page = await OpenAsync("/new", "alice");
        await page.GetByLabel("Task").FillAsync("Half a thought");
        // Only the open list uses the login. It ends with it, and the login server still knows the browser.
        await Expect(page.GetByText("Your login has ended")).ToBeVisibleAsync(new() { Timeout = 60_000 });
        await Button(page).ClickAsync();
        await Expect(page).ToHaveURLAsync($"{_system.Address}/new");
        await Expect(page.GetByLabel("Task")).ToHaveValueAsync("Half a thought");
        await Expect(page.GetByText("No sessions yet").Or(page.GetByRole(AriaRole.Listitem)).First).ToBeVisibleAsync();
    }

    [Fact]
    public async Task A_login_ends_after_some_time_also_when_it_is_used()
    {
        await using var system = await Shared.InstallAsync(withRunners: false, new Dictionary<string, string>(server.Settings)
        {
            ["Login:Lifetime"] = "01:00:00",
            ["Login:MaxLifetime"] = "00:00:15"
        });
        var page = await OpenPageAsync($"{system.Address}{Routes.Login}", null);
        await SignInAsync(page, "alice");
        await Expect(page.GetByText("No sessions yet")).ToBeVisibleAsync();
        // The open list ends too, not only the next call.
        await Expect(page.GetByText("Your login has ended")).ToBeVisibleAsync(new() { Timeout = 30_000 });
        Assert.Equal(401, (await page.APIRequest.GetAsync($"{system.Address}{Routes.Sessions}")).Status);
    }

    [Fact]
    public async Task Signing_in_in_another_tab_is_enough()
    {
        var first = await OpenPageAsync($"{_system.Address}/new", null);
        await Expect(Button(first)).ToBeVisibleAsync();
        var second = await first.Context.NewPageAsync();
        await second.GotoAsync($"{_system.Address}{Routes.Login}");
        await SignInAsync(second, "alice");
        await Expect(second.GetByLabel("Task")).ToBeVisibleAsync();
        await Expect(first.GetByLabel("Task")).ToBeVisibleAsync(new() { Timeout = 30_000 });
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
    public async Task The_profile_says_who_is_signed_in()
    {
        var page = await OpenAsync("/profile", "alice");
        await Expect(page.Locator(".facts dt")).ToHaveTextAsync(["Name", "User name", "Signed in with", "Subject", "Login ends"]);
        await Expect(page.GetByText("Alice A", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(page.GetByText("alice", new() { Exact = true })).ToBeVisibleAsync();
        await Expect(page.GetByText("Counts from the last use.", new() { Exact = true })).ToBeVisibleAsync();

        var response = await page.APIRequest.GetAsync($"{_system.Address}{Routes.Me}");
        Assert.Equal(200, response.Status);
        var me = JsonSerializer.Deserialize<Me>(await response.TextAsync(), ContractJson.Options)!;
        Assert.Equal(("Alice A", "alice", "localhost"), (me.Name, me.UserName, me.SignedInWith));
        Assert.False(string.IsNullOrEmpty(me.Subject));
        Assert.NotNull(me.Until);
        Assert.InRange(me.Until.Value, DateTimeOffset.UtcNow.AddSeconds(-10), DateTimeOffset.UtcNow.AddSeconds(60));
    }

    [Fact]
    public async Task Signing_out_ends_the_login_of_this_browser()
    {
        var page = await OpenAsync("/profile", "alice");
        await page.GetByRole(AriaRole.Button, new() { Name = "Sign out" }).ClickAsync();
        await Expect(page.GetByText("You are signed out")).ToBeVisibleAsync(new() { Timeout = 60_000 });
        Assert.Equal(401, (await page.APIRequest.GetAsync($"{_system.Address}{Routes.Sessions}")).Status);

        // The login server still knows the browser, and has to ask all the same.
        await page.GetByRole(AriaRole.Link, new() { Name = "Sign in" }).ClickAsync();
        await Expect(page.GetByLabel("Password", new() { Exact = true })).ToBeVisibleAsync();
    }

    [Fact]
    public async Task Signing_out_forgets_unsent_texts_and_keeps_the_theme()
    {
        var page = await OpenAsync("/new", "alice");
        await page.GetByRole(AriaRole.Button, new() { Name = "Dark mode" }).ClickAsync();
        await page.GetByLabel("Task").FillAsync("Half a thought");
        await page.WaitForFunctionAsync("() => localStorage.getItem('unsent new') === 'Half a thought'");

        await page.GotoAsync($"{_system.Address}/profile");
        await page.GetByRole(AriaRole.Button, new() { Name = "Sign out" }).ClickAsync();
        await Expect(page.GetByText("You are signed out")).ToBeVisibleAsync(new() { Timeout = 60_000 });
        Assert.Null(await page.EvaluateAsync<string?>("() => localStorage.getItem('unsent new')"));
        Assert.Equal("dark", await page.EvaluateAsync<string?>("() => localStorage.getItem('theme')"));
    }

    [Fact]
    public async Task A_link_from_another_site_signs_nobody_out()
    {
        var page = await OpenAsync("/new", "alice");
        await Expect(page.GetByLabel("Task")).ToBeVisibleAsync();
        // As a page of its own site. The browser then doesn't send our cookie, but an answer could delete it.
        await page.GotoAsync($"data:text/html,<a href='{_system.Address}/signout-oidc'>Look at this</a>");
        await page.GetByText("Look at this").ClickAsync();
        await page.WaitForURLAsync($"{_system.Address}/signout-oidc");
        Assert.Equal(200, (await page.APIRequest.GetAsync($"{_system.Address}{Routes.Sessions}")).Status);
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
        var page = await OpenPageAsync($"{_system.Address}/signin-oidc?code=made-up&state=made-up", null);
        await Expect(page.GetByText("Signing in didn't work")).ToBeVisibleAsync();
    }
}
