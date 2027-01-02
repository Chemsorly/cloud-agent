extern alias Gallery;

using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CloudAgent.System.Tests;

/// <summary>The chat view with everything it can show.</summary>
[Collection(nameof(Alone))]
public sealed class GalleryTests : PageTests
{
    private readonly GalleryApp _gallery = new();

    public override async Task DisposeAsync()
    {
        await base.DisposeAsync();
        await _gallery.DisposeAsync();
    }

    [Theory]
    [InlineData("desktop", ColorScheme.Light), InlineData("desktop", ColorScheme.Dark)]
    [InlineData("phone", ColorScheme.Light), InlineData("phone", ColorScheme.Dark)]
    public async Task Everything_can_be_drawn(string device, ColorScheme colors)
    {
        var page = await OpenPageAsync(_gallery.Address, null, phone: device == "phone", colors: colors);
        var problems = new List<string>();
        page.Dialog += (_, dialog) => problems.Add($"script ran: {dialog.Message}");
        page.Request += (_, request) =>
        {
            if (!request.Url.StartsWith(_gallery.Address) && !request.Url.StartsWith("data:"))
                problems.Add($"loaded {request.Url}");
        };
        page.PageError += (_, error) => problems.Add(error);
        await Expect(page.Locator(".sample")).ToHaveCountAsync(15);
        await page.EvaluateAsync("document.fonts.ready");
        await page.ScreenshotAsync(new() { Path = Pictures.PathOf($"chat-{device}-{colors}"), FullPage = true });

        // The same with everything open.
        for (var i = 0; i < 50 && await page.Locator("details:not([open])").CountAsync() > 0; i++)
        {
            await page.EvaluateAsync("document.querySelectorAll('details:not([open]) > summary').forEach(s => s.click())");
            await page.WaitForTimeoutAsync(200);
        }
        await page.ScreenshotAsync(new() { Path = Pictures.PathOf($"chat-{device}-{colors}-open"), FullPage = true });

        Assert.Empty(problems);
        Assert.Equal(0, await page.EvaluateAsync<int>("document.documentElement.scrollWidth - document.documentElement.clientWidth"));
    }

    [Fact]
    public async Task The_state_line_is_in_the_gallery()
    {
        var page = await OpenPageAsync(_gallery.Address, null);
        await Expect(page.Locator(".state .what")).ToHaveTextAsync("2 of 5 done · Running the tests");
        await Expect(page.Locator(".state .context")).ToHaveTextAsync("Context 12 %");
    }

    [Theory, InlineData("chromium"), InlineData("webkit")]
    public async Task A_long_chat_opens_at_the_end_and_stays_where_somebody_reads(string browser)
    {
        var page = await OpenPageAsync($"{_gallery.Address}/long", null, browser, phone: true);
        var chat = page.Locator(".chat");
        await Expect(page.GetByText("Answer number 134.")).ToBeInViewportAsync();

        // New messages move the view only at the end.
        await page.EvaluateAsync("document.getElementById('more').click()");
        await Expect(page.GetByText("Something new at the end.")).ToBeInViewportAsync();

        // Also when something grows just after the view has moved.
        await chat.EvaluateAsync("c => { c.scrollTop -= 1; c.firstElementChild.style.paddingBottom = '300px'; }");
        await page.WaitForTimeoutAsync(300);
        Assert.InRange(await chat.EvaluateAsync<int>("c => Math.round(c.scrollHeight - c.scrollTop - c.clientHeight)"), 0, 2);
        await Expect(page.GetByLabel("To the newest message")).ToHaveCountAsync(0);

        await chat.EvaluateAsync("c => c.scrollTop -= 3000");
        await Expect(page.GetByLabel("To the newest message")).ToBeVisibleAsync();
        var place = await chat.EvaluateAsync<int>("c => Math.round(c.scrollTop)");
        await page.EvaluateAsync("document.getElementById('more').click()");
        await Expect(page.GetByText("Something new at the end.")).ToHaveCountAsync(2);
        Assert.InRange(await chat.EvaluateAsync<int>("c => Math.round(c.scrollTop)"), place - 2, place + 2);

        // Up to the very first message. What is on the screen stays there while older ones are put on top.
        for (var i = 0; i < 60 && await page.GetByText("Prompt number 1", new() { Exact = true }).CountAsync() == 0; i++)
        {
            await chat.EvaluateAsync("c => c.scrollTop = 0");
            await page.WaitForTimeoutAsync(150);
        }
        await Expect(page.GetByText("Prompt number 1", new() { Exact = true })).ToHaveCountAsync(1);

        await page.GetByLabel("To the newest message").ClickAsync();
        await Expect(page.GetByText("Something new at the end.").Last).ToBeInViewportAsync();
    }

    private sealed class GalleryApp : WebApplicationFactory<Gallery::Program>
    {
        public GalleryApp()
        {
            UseKestrel(0);
            StartServer();
        }

        public string Address => $"http://localhost:{ClientOptions.BaseAddress.Port}";
    }
}
