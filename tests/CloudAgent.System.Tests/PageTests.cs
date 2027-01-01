using Microsoft.Playwright;

namespace CloudAgent.System.Tests;

/// <summary>
/// Tests that open pages. Each one closes its own at the end: an open page goes on following its session, and dozens of them need more
/// memory and processor than the machines at GitHub have.
/// </summary>
public abstract class PageTests : IAsyncLifetime
{
    private readonly List<IPage> _pages = [];

    /// <inheritdoc cref="Browsers.OpenAsync"/>
    protected async Task<IPage> OpenPageAsync(
        string address, string? user, string browser = "chromium", bool phone = false, ColorScheme colors = ColorScheme.Light)
    {
        var page = await (await Shared.Browsers).OpenAsync(address, user, browser, phone, colors);
        lock (_pages)
            _pages.Add(page);
        return page;
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public virtual Task DisposeAsync() => Task.WhenAll(_pages.Select(p => p.Context.CloseAsync()));
}
