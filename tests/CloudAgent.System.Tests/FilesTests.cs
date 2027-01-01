using System.Diagnostics;
using CloudAgent.Contracts;
using CloudAgent.TestHost;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CloudAgent.System.Tests;

/// <summary>Files on their way in and out, with real runners.</summary>
public sealed class FilesTests(Complete fixture) : PageTests, IClassFixture<Complete>
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    private readonly CloudAgent.TestHost.Installation _system = fixture.System;

    private async Task<IPage> OpenAsync(string user, string path = "", bool phone = false) =>
        await OpenPageAsync($"{_system.Address}/{path}", user, phone: phone);

    /// <summary>A session that has done something and sleeps now.</summary>
    private async Task<(TestSession, string Workspace)> AsleepAsync(Action<string>? prepare = null)
    {
        var session = await _system.NewSessionAsync("model");
        await _system.EndOfAsync(session, session.FirstPrompt);
        var workspace = Path.Combine(_system.Cluster.DriveOf(session.Id), "workspace");
        prepare?.Invoke(workspace);
        await session.SqlAsync("update sessions set last_activity = now() - interval '1 day' where id = $1");
        await _system.UntilStateAsync(session, SessionState.Asleep);
        return (session, workspace);
    }

    [Fact]
    public async Task Files_are_picked_pasted_and_dropped_and_reach_the_agent()
    {
        var user = $"user-{Guid.NewGuid():N}";
        var page = await OpenAsync(user, "new");
        var files = page.GetByLabel("Attached files").GetByRole(AriaRole.Listitem);
        await page.GetByLabel("Attach files").SetInputFilesAsync(
        [
            new FilePayload { Name = "plan.png", MimeType = "image/png", Buffer = Png },
            new FilePayload { Name = "wrong.txt", MimeType = "text/plain", Buffer = "wrong"u8.ToArray() }
        ]);
        await Expect(files).ToHaveCountAsync(2);
        foreach (var kind in new[] { "paste", "drop" })
            await page.EvaluateAsync("""
                kind => {
                    const data = new DataTransfer();
                    data.items.add(new File([`by ${kind}`], `${kind}.txt`, { type: 'text/plain' }));
                    const options = { bubbles: true, cancelable: true };
                    document.querySelector('textarea').dispatchEvent(kind === 'paste'
                        ? new ClipboardEvent('paste', { ...options, clipboardData: data }) : new DragEvent('drop', { ...options, dataTransfer: data }));
                }
                """, kind);
        await Expect(files).ToHaveCountAsync(4);
        await page.GetByRole(AriaRole.Button, new() { Name = "Remove wrong.txt" }).ClickAsync();
        await page.GetByLabel("Task").FillAsync("parts please");
        await page.ScreenshotAsync(new() { Path = Pictures.PathOf("app-attached") });
        await page.GetByRole(AriaRole.Button, new() { Name = "Start" }).ClickAsync();

        // The image is in the chat, and all three are in the workspace.
        await Expect(page.GetByRole(AriaRole.Img, new() { Name = "plan.png" })).ToBeVisibleAsync();
        await page.WaitForFunctionAsync("() => document.querySelector('.thumb').naturalWidth === 1");
        await Expect(page.Locator(".say")).ToContainTextAsync("resource_link");
        var workspace = Path.Combine(_system.Cluster.DriveOf(Guid.Parse(page.Url[^36..])), "workspace/attachments");
        Assert.Equal(["drop.txt", "paste.txt", "plan.png"], Directory.GetFiles(workspace).Select(f => Path.GetFileName(f)!).Order());
        Assert.Equal("by paste", File.ReadAllText(Path.Combine(workspace, "paste.txt")));
        Assert.Equal(Png, File.ReadAllBytes(Path.Combine(workspace, "plan.png")));
    }

    [Fact]
    public async Task A_file_for_a_sleeping_session_wakes_it_up_and_the_agent_sees_it()
    {
        var (session, workspace) = await AsleepAsync();
        var page = await OpenAsync(session.User);
        // The file is picked before the script is there.
        await page.RouteAsync("**/chat*.js", async route =>
        {
            await Task.Delay(1000);
            await route.ContinueAsync();
        });
        await page.GotoAsync($"{_system.Address}/s/{session.Id}");
        await Expect(page.GetByText("Asleep")).ToBeVisibleAsync();
        await page.GetByLabel("Attach files").SetInputFilesAsync(new FilePayload { Name = "notes.txt", MimeType = "text/plain", Buffer = "one"u8.ToArray() });
        // Without a word.
        await page.GetByRole(AriaRole.Button, new() { Name = "Send" }).ClickAsync();
        await Expect(page.Locator(".say").Last).ToContainTextAsync("notes.txt", new() { Timeout = 30_000 });
        Assert.Equal("one", File.ReadAllText(Path.Combine(workspace, "attachments/notes.txt")));
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task The_workspace_can_be_looked_through(bool phone)
    {
        const string script = "<script>alert('ran')</script>";
        var (session, workspace) = await AsleepAsync(folder =>
        {
            Directory.CreateDirectory(Path.Combine(folder, "report/images"));
            File.WriteAllText(Path.Combine(folder, "report/report.md"), $"# The report\n\nAll *good*.\n\n{script}");
            File.WriteAllText(Path.Combine(folder, "page #1?.html"), $"<title>page</title>{script}");
            File.WriteAllText(Path.Combine(folder, "drawing.svg"), $"<svg xmlns=\"http://www.w3.org/2000/svg\"><text>drawn</text>{script}</svg>");
            File.WriteAllText(Path.Combine(folder, "tool.py"), "import os\n\n# says hello\nprint('hello', 42)\n");
            File.WriteAllBytes(Path.Combine(folder, "report/images/plan.png"), Png);
            File.WriteAllBytes(Path.Combine(folder, "data.bin"), [1, 0, 2]);
        });
        var page = await OpenAsync(session.User, $"s/{session.Id}", phone);
        page.Dialog += (_, dialog) => Assert.Fail($"A script ran: {dialog.Message}");
        await page.GetByRole(AriaRole.Link, new() { Name = "Files", Exact = true }).ClickAsync();
        var files = page.GetByRole(AriaRole.Complementary, new() { Name = "Files" });
        await files.GetByText("Wake up and show files").ClickAsync();
        await Expect(files.GetByText("report")).ToBeVisibleAsync(new() { Timeout = 30_000 });
        await Expect(files.GetByText("used")).ToBeVisibleAsync();
        await page.ScreenshotAsync(new() { Path = Pictures.PathOf($"app-files-{(phone ? "phone" : "desktop")}") });

        await files.GetByText("report").ClickAsync();
        await files.GetByText("report.md").ClickAsync();
        await Expect(files.GetByRole(AriaRole.Heading, new() { Name = "The report" })).ToBeVisibleAsync();
        await Expect(files.Locator("em")).ToHaveTextAsync("good");
        await page.ScreenshotAsync(new() { Path = Pictures.PathOf($"app-file-{(phone ? "phone" : "desktop")}") });
        await page.GoBackAsync();
        await files.GetByText("images").ClickAsync();
        await files.GetByText("plan.png").ClickAsync();
        await page.WaitForFunctionAsync("() => document.querySelector('.shown img')?.naturalWidth === 1");
        await files.GetByLabel("Back to the folder").ClickAsync();
        await files.GetByText("Workspace").ClickAsync();

        foreach (var (name, text) in new[] { ("page #1?.html", script), ("drawing.svg", script), ("tool.py", "# says hello"), ("data.bin", "This is not a text") })
        {
            await files.GetByText(name).ClickAsync();
            await Expect(files.Locator(".shown")).ToContainTextAsync(text);
            await files.GetByLabel("Back to the folder").ClickAsync();
        }

        // Opened directly, it is a download and not a page.
        foreach (var name in new[] { "page #1?.html", "drawing.svg" })
        {
            var download = await page.RunAndWaitForDownloadAsync(() => page.EvaluateAsync("address => { location.href = address; }",
                $"{Routes.For(Routes.SessionFile, session.Id)}?path={Uri.EscapeDataString(name)}"));
            Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(workspace, name)), await File.ReadAllBytesAsync(await PathOf(download)));
        }
        // The login of the tests is a header, and a browser doesn't send it for the link itself. See LoginTests for the real one.
        var archive = await page.RunAndWaitForDownloadAsync(() => files.GetByLabel("Download this folder").EvaluateAsync("link => { location.href = link.href; }"));
        Assert.Equal("workspace.zip", archive.SuggestedFilename);

        await files.GetByLabel("Close files").ClickAsync();
        await Expect(files).ToHaveCountAsync(0);
        await Expect(page.GetByLabel("Message")).ToBeVisibleAsync();
    }

    [Theory, InlineData(false), InlineData(true)]
    public async Task A_picture_of_the_agent_is_in_the_chat_also_while_the_session_sleeps(bool phone)
    {
        var session = await _system.NewSessionAsync("model");
        await _system.EndOfAsync(session, session.FirstPrompt);
        var workspace = Path.Combine(_system.Cluster.DriveOf(session.Id), "workspace");
        File.WriteAllBytes(Path.Combine(workspace, "plot.png"), Png);

        var said = await session.PromptAsync("say ![plot](plot.png)");
        await _system.EndOfAsync(session, said);
        var drawn = await session.PromptAsync("picture");
        await _system.EndOfAsync(session, drawn);
        await session.SqlAsync("update sessions set last_activity = now() - interval '1 day' where id = $1");
        await _system.UntilStateAsync(session, SessionState.Asleep);
        File.Delete(Path.Combine(workspace, "plot.png"));

        var page = await OpenAsync(session.User, $"s/{session.Id}", phone);
        await page.WaitForFunctionAsync("() => document.querySelector('.picture')?.naturalWidth === 1");
        await page.Locator(".steps summary").Filter(new() { HasText = "Picture" }).First.ClickAsync();
        await page.WaitForFunctionAsync("() => [...document.querySelectorAll('.picture')].filter(i => i.naturalWidth === 1).length === 2");
        await page.ScreenshotAsync(new() { Path = Pictures.PathOf($"app-picture-{(phone ? "phone" : "desktop")}") });
    }

    [Fact]
    public async Task A_picture_arrives_in_an_open_chat()
    {
        var session = await _system.NewSessionAsync("model");
        await _system.EndOfAsync(session, session.FirstPrompt);
        var workspace = Path.Combine(_system.Cluster.DriveOf(session.Id), "workspace");
        File.WriteAllBytes(Path.Combine(workspace, "plot.png"), Png);
        var page = await OpenAsync(session.User, $"s/{session.Id}");

        var said = await session.PromptAsync("say ![plot](plot.png)");
        await _system.EndOfAsync(session, said);
        await page.WaitForFunctionAsync("() => document.querySelector('.picture')?.naturalWidth === 1");

        var drawn = await session.PromptAsync("picture");
        await _system.EndOfAsync(session, drawn);
        await page.Locator(".steps summary").Filter(new() { HasText = "Picture" }).First.ClickAsync();
        await page.WaitForFunctionAsync("() => [...document.querySelectorAll('.picture')].filter(i => i.naturalWidth === 1).length === 2");
    }

    /// <summary>The browser runs in a container, so the file has to be fetched from there.</summary>
    private static async Task<string> PathOf(IDownload download)
    {
        var path = Path.GetTempFileName();
        await using var from = await download.CreateReadStreamAsync();
        await using var to = File.Create(path);
        await from.CopyToAsync(to);
        return path;
    }

    [Fact]
    public async Task A_large_download_does_not_go_through_the_memory_of_the_api()
    {
        const long size = 1L << 30;
        var session = await _system.NewSessionAsync("model");
        await _system.EndOfAsync(session, session.FirstPrompt);
        await using (var file = File.Create(Path.Combine(_system.Cluster.DriveOf(session.Id), "workspace/large")))
            file.SetLength(size);

        // Both replicas and this client are one process here.
        var before = GC.GetTotalMemory(forceFullCollection: true);
        var most = 0L;
        using var response = await session.Browser.GetAsync(
            $"{Routes.For(Routes.SessionFile, session.Id)}?path=large", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(size, response.Content.Headers.ContentLength);
        await using var content = await response.Content.ReadAsStreamAsync();
        var (buffer, read, clock) = (new byte[81920], 0L, Stopwatch.StartNew());
        while (await content.ReadAsync(buffer) is > 0 and var count)
        {
            read += count;
            if (clock.ElapsedMilliseconds < 50)
                continue;
            most = Math.Max(most, GC.GetTotalMemory(false) - before);
            clock.Restart();
        }
        Assert.Equal(size, read);
        Assert.True(most < 200_000_000, $"{most / 1_000_000} MB more memory");
    }
}
