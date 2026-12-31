using CloudAgent.TestHost;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Microsoft.Playwright;

namespace CloudAgent.System.Tests;

/// <summary>Real browsers in a container of their own, so nothing has to be installed.</summary>
public sealed class Browsers : IAsyncDisposable
{
    /// <summary>The browsers have to fit the package.</summary>
    private static readonly string Version = typeof(Playwright).Assembly.GetName().Version!.ToString(3);

    private readonly IContainer _container = new ContainerBuilder($"mcr.microsoft.com/playwright:v{Version}-noble")
        .WithCommand("npx", "-y", $"playwright@{Version}", "run-server", "--port", "3000", "--host", "0.0.0.0")
        .WithPortBinding(3000, assignRandomHostPort: true)
        .WithCreateParameterModifier(p => p.HostConfig!.IpcMode = "host")
        .WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Listening on"))
        .Build();

    private IPlaywright? _playwright;
    private Dictionary<string, IBrowser> _browsers = [];

    public async Task StartAsync()
    {
        await _container.StartAsync();
        _playwright = await Playwright.CreateAsync();
        // The browsers reach the API through this connection, wherever the tests run.
        var options = new BrowserTypeConnectOptions { ExposeNetwork = "localhost" };
        var address = $"ws://{_container.Hostname}:{_container.GetMappedPublicPort(3000)}/";
        _browsers = new Dictionary<string, IBrowser>
        {
            ["chromium"] = await _playwright.Chromium.ConnectAsync(address, options),
            ["webkit"] = await _playwright.Webkit.ConnectAsync(address, options)
        };
    }

    /// <summary>A device of its own: nothing is shared with other pages.</summary>
    /// <param name="user">Null for somebody who isn't signed in.</param>
    public async Task<IPage> OpenAsync(string address, string? user, string browser = "chromium", bool phone = false, ColorScheme colors = ColorScheme.Light)
    {
        var options = phone
            ? new BrowserNewContextOptions { ViewportSize = new() { Width = 390, Height = 844 }, HasTouch = true, IsMobile = true }
            : new BrowserNewContextOptions { ViewportSize = new() { Width = 1280, Height = 800 } };
        options.ColorScheme = colors;
        if (user is not null)
            options.ExtraHTTPHeaders = [new(TestLogin.Header, user)];
        var context = await _browsers[browser].NewContextAsync(options);
        context.SetDefaultTimeout(15_000);
        Assertions.SetDefaultExpectTimeout(15_000);
        var page = await context.NewPageAsync();
        await page.GotoAsync(address);
        // Many things run beside each other, and the first start of the app takes a while. The page is empty until then.
        await page.WaitForFunctionAsync("() => document.body.innerText.trim() !== ''", null, new() { Timeout = 60_000 });
        return page;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var browser in _browsers.Values)
            await browser.DisposeAsync();
        _playwright?.Dispose();
        await _container.DisposeAsync();
    }
}
