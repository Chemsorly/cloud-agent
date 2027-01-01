using System.Net.Http.Json;
using CloudAgent.Contracts;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CloudAgent.System.Tests;

/// <summary>Without a login server.</summary>
public sealed class Local() : Fixture(withRunners: false, new Dictionary<string, string>
{
    ["Login:Authority"] = "", ["Login:AdminPassword"] = LocalLoginTests.Right
});

public sealed class LocalLoginTests(Local local) : PageTests, IClassFixture<Local>
{
    public const string Right = "right-password-for-tests";

    private readonly CloudAgent.TestHost.Installation _system = local.System;

    /// <summary>As somebody else, so the tests don't use up the tries of each other.</summary>
    private async Task<IPage> OpenAsync(string path, string address, bool phone = false, ColorScheme colors = ColorScheme.Light)
    {
        var page = await OpenPageAsync($"{_system.Address}{path}", null, phone: phone, colors: colors);
        await page.Context.SetExtraHTTPHeadersAsync([new("X-Forwarded-For", address)]);
        return page;
    }

    private static async Task SignInAsync(IPage page, string password)
    {
        await page.GetByLabel("Password").FillAsync(password);
        await page.GetByRole(AriaRole.Button, new() { Name = "Sign in" }).ClickAsync();
    }

    [Fact]
    public async Task Admin_signs_in_stays_signed_in_and_signs_out()
    {
        var page = await OpenAsync("/profile", "203.0.113.1");
        await SignInAsync(page, Right);
        // The same page, now with its content.
        await Expect(page.Locator(".facts dt")).ToHaveTextAsync(["User name", "Signed in with", "Subject", "Login ends"]);
        await Expect(page.Locator(".facts dd").First).ToHaveTextAsync("admin");
        await page.ReloadAsync();
        await Expect(page.Locator(".facts dd").First).ToHaveTextAsync("admin");

        await page.GetByRole(AriaRole.Button, new() { Name = "Sign out" }).ClickAsync();
        await Expect(page.GetByLabel("Password")).ToBeVisibleAsync();
        Assert.Equal(401, (await page.APIRequest.GetAsync($"{_system.Address}{Routes.Sessions}")).Status);
    }

    [Theory]
    [InlineData("desktop", ColorScheme.Light), InlineData("desktop", ColorScheme.Dark)]
    [InlineData("phone", ColorScheme.Light), InlineData("phone", ColorScheme.Dark)]
    public async Task A_wrong_password_and_too_many_tries_are_said(string device, ColorScheme colors)
    {
        var address = $"203.0.113.{10 + (device == "phone" ? 1 : 0) + (colors == ColorScheme.Dark ? 2 : 0)}";
        var page = await OpenAsync("/", address, device == "phone", colors);
        if (device == "phone")
            await page.SetViewportSizeAsync(360, 740);
        // What password managers look for.
        await Expect(page.Locator("form input[autocomplete=username]")).ToHaveValueAsync("admin");
        await Expect(page.Locator("form input[type=password][autocomplete=current-password]")).ToBeVisibleAsync();
        await page.EvaluateAsync("document.fonts.ready");
        await page.ScreenshotAsync(new() { Path = Pictures.PathOf($"password-{device}-{colors}") });
        Assert.Equal(0, await page.EvaluateAsync<int>("document.documentElement.scrollWidth - document.documentElement.clientWidth"));

        await SignInAsync(page, "wrong");
        await Expect(page.GetByRole(AriaRole.Alert)).ToHaveTextAsync("This password is wrong.");
        // Each of the two replicas counts for itself.
        foreach (var replica in _system.Replicas)
        {
            using var client = replica.Browser(null);
            client.DefaultRequestHeaders.Add("X-Forwarded-For", address);
            for (var i = 0; i < 5; i++)
                await client.PostAsJsonAsync(Routes.SignIn, new PasswordLogin("wrong"));
        }
        await SignInAsync(page, Right);
        await Expect(page.GetByRole(AriaRole.Alert)).ToHaveTextAsync("Too many tries. Wait a minute, then try again.");
        await page.ScreenshotAsync(new() { Path = Pictures.PathOf($"password-{device}-{colors}-too-many") });
    }

    [Fact]
    public async Task What_was_typed_is_kept_while_signing_in_again()
    {
        var page = await OpenAsync("/new", "203.0.113.20");
        await SignInAsync(page, Right);
        await page.GetByLabel("Task").FillAsync("Half a thought");
        await page.WaitForFunctionAsync("() => localStorage.getItem('unsent new') === 'Half a thought'");
        await page.Context.ClearCookiesAsync();
        await page.ReloadAsync();
        await SignInAsync(page, Right);
        await Expect(page.GetByLabel("Task")).ToHaveValueAsync("Half a thought");
    }
}
