using System.Diagnostics;
using System.Net;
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

    [Theory, InlineData(false), InlineData(true)]
    public async Task Files_are_uploaded_into_the_open_folder(bool phone)
    {
        var session = await _system.NewSessionAsync("model");
        await _system.EndOfAsync(session, session.FirstPrompt);
        var workspace = Path.Combine(_system.Cluster.DriveOf(session.Id), "workspace");
        var folder = Directory.CreateDirectory(Path.Combine(workspace, "sub")).FullName;
        if (OperatingSystem.IsLinux())
            File.SetUnixFileMode(folder, (UnixFileMode)0b111_111_111);

        var page = await OpenAsync(session.User, $"s/{session.Id}", phone);
        await page.GetByRole(AriaRole.Link, new() { Name = "Files", Exact = true }).ClickAsync();
        var files = page.GetByRole(AriaRole.Complementary, new() { Name = "Files" });
        await Expect(files.GetByText("sub")).ToBeVisibleAsync(new() { Timeout = 30_000 });
        await files.GetByText("sub").ClickAsync();
        await Expect(files.GetByLabel("Upload files")).ToBeVisibleAsync();

        await files.GetByLabel("Upload files").SetInputFilesAsync(
            new FilePayload { Name = "up.txt", MimeType = "text/plain", Buffer = "one"u8.ToArray() });
        await Expect(files.GetByText("up.txt")).ToBeVisibleAsync(new() { Timeout = 30_000 });
        await Steps.UntilAsync(() => Task.FromResult(File.Exists(Path.Combine(folder, "up.txt"))));
        Assert.Equal("one", File.ReadAllText(Path.Combine(folder, "up.txt")));

        await files.EvaluateAsync("""
            element => {
                const data = new DataTransfer();
                data.items.add(new File(['by drop one'], 'drop1.txt', { type: 'text/plain' }));
                data.items.add(new File(['by drop two'], 'drop2.txt', { type: 'text/plain' }));
                const options = { bubbles: true, cancelable: true };
                element.dispatchEvent(new DragEvent('dragover', { ...options, dataTransfer: data }));
                element.dispatchEvent(new DragEvent('drop', { ...options, dataTransfer: data }));
            }
            """);
        await Expect(files.GetByText("drop1.txt")).ToBeVisibleAsync(new() { Timeout = 30_000 });
        await Expect(files.GetByText("drop2.txt")).ToBeVisibleAsync(new() { Timeout = 30_000 });
        await Steps.UntilAsync(() => Task.FromResult(File.Exists(Path.Combine(folder, "drop1.txt"))
                                                  && File.Exists(Path.Combine(folder, "drop2.txt"))));
        Assert.Equal("by drop one", File.ReadAllText(Path.Combine(folder, "drop1.txt")));
        Assert.Equal("by drop two", File.ReadAllText(Path.Combine(folder, "drop2.txt")));
        await Expect(page.GetByLabel("Attached files").GetByRole(AriaRole.Listitem)).ToHaveCountAsync(0);

        await files.GetByLabel("Upload files").SetInputFilesAsync(
            new FilePayload { Name = "up.txt", MimeType = "text/plain", Buffer = "two"u8.ToArray() });
        var uploads = files.GetByLabel("Uploads");
        await Expect(uploads.GetByText("Is there already")).ToBeVisibleAsync(new() { Timeout = 30_000 });
        Assert.Equal("one", File.ReadAllText(Path.Combine(folder, "up.txt")));
        await uploads.GetByRole(AriaRole.Button, new() { Name = "Replace" }).ClickAsync();
        await Steps.UntilAsync(() => Task.FromResult(File.ReadAllText(Path.Combine(folder, "up.txt")) == "two"));
        await Expect(uploads.GetByRole(AriaRole.Listitem)).ToHaveCountAsync(0);
    }

    [Fact]
    public async Task A_large_upload_does_not_go_through_the_memory_of_the_api()
    {
        const long size = 300_000_000;
        var session = await _system.NewSessionAsync("model");
        await _system.EndOfAsync(session, session.FirstPrompt);
        var workspace = Path.Combine(_system.Cluster.DriveOf(session.Id), "workspace");

        // Both replicas and this client are one process here.
        var before = GC.GetTotalMemory(forceFullCollection: true);
        var most = 0L;
        var upload = session.Browser.PutAsync(
            $"{Routes.For(Routes.SessionFile, session.Id)}?path=large", new GeneratedContent(size));
        while (!upload.IsCompleted)
        {
            most = Math.Max(most, GC.GetTotalMemory(false) - before);
            await Task.Delay(50);
        }
        using var response = await upload;
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(size, new FileInfo(Path.Combine(workspace, "large")).Length);
        Assert.True(most < 100_000_000, $"{most / 1_000_000} MB more memory");
    }

    [Fact]
    public async Task An_upload_existing_on_the_drive_is_refused_by_the_runner()
    {
        var session = await _system.NewSessionAsync("model");
        await _system.EndOfAsync(session, session.FirstPrompt);
        var workspace = Path.Combine(_system.Cluster.DriveOf(session.Id), "workspace");
        File.WriteAllText(Path.Combine(workspace, "there.txt"), "old");
        var address = $"{Routes.For(Routes.SessionFile, session.Id)}?path=there.txt";

        using var refused = await session.Browser.PutAsync(address, new ByteArrayContent("new"u8.ToArray()));
        Assert.Equal(HttpStatusCode.PreconditionFailed, refused.StatusCode);
        Assert.Equal("old", File.ReadAllText(Path.Combine(workspace, "there.txt")));
        using var replaced = await session.Browser.PutAsync(address + "&replace=true", new ByteArrayContent("new"u8.ToArray()));
        Assert.Equal(HttpStatusCode.NoContent, replaced.StatusCode);
        Assert.Equal("new", File.ReadAllText(Path.Combine(workspace, "there.txt")));
    }

    [Fact]
    public async Task An_upload_shows_progress_until_it_is_done()
    {
        var session = await _system.NewSessionAsync("model");
        await _system.EndOfAsync(session, session.FirstPrompt);
        var workspace = Path.Combine(_system.Cluster.DriveOf(session.Id), "workspace");
        var page = await OpenAsync(session.User, $"s/{session.Id}");
        var holdFolder = false;
        await page.RouteAsync("**/api/sessions/*/folder*", async route =>
        {
            if (holdFolder)
                await Task.Delay(TimeSpan.FromMilliseconds(1500));
            await route.ContinueAsync();
        });
        await page.RouteAsync("**/api/sessions/*/file*", async route =>
        {
            if (route.Request.Method != "PUT")
            {
                await route.ContinueAsync();
                return;
            }
            holdFolder = true;
            await Task.Delay(TimeSpan.FromMilliseconds(1500));
            await route.ContinueAsync();
        });
        await page.GetByRole(AriaRole.Link, new() { Name = "Files", Exact = true }).ClickAsync();
        var files = page.GetByRole(AriaRole.Complementary, new() { Name = "Files" });
        await Expect(files.GetByLabel("Upload files")).ToBeVisibleAsync(new() { Timeout = 30_000 });
        await files.GetByLabel("Upload files").SetInputFilesAsync(
            new FilePayload { Name = "slow.txt", MimeType = "text/plain", Buffer = "slow"u8.ToArray() });
        var uploads = files.GetByLabel("Uploads");
        var progress = uploads.Locator("progress");
        await Expect(progress).ToBeVisibleAsync(new() { Timeout = 10_000 });
        await Expect(progress).ToHaveAttributeAsync("value", "100", new() { Timeout = 10_000 });
        await Expect(uploads.GetByRole(AriaRole.Listitem)).ToHaveCountAsync(0, new() { Timeout = 30_000 });
        Assert.True(File.Exists(Path.Combine(workspace, "slow.txt")));
    }

    [Fact]
    public async Task A_drop_on_the_files_panel_without_an_upload_button_attaches_to_the_message()
    {
        var session = await _system.NewSessionAsync("model");
        await _system.EndOfAsync(session, session.FirstPrompt);
        var workspace = Path.Combine(_system.Cluster.DriveOf(session.Id), "workspace");
        File.WriteAllText(Path.Combine(workspace, "shown.txt"), "shown");
        var page = await OpenAsync(session.User, $"s/{session.Id}?files=/&file=shown.txt");
        var files = page.GetByRole(AriaRole.Complementary, new() { Name = "Files" });
        await Expect(files.GetByText("shown")).ToBeVisibleAsync(new() { Timeout = 30_000 });
        await Expect(files.GetByLabel("Upload files")).ToHaveCountAsync(0);
        await files.EvaluateAsync("""
            element => {
                const data = new DataTransfer();
                data.items.add(new File(['kept'], 'drop.txt', { type: 'text/plain' }));
                const options = { bubbles: true, cancelable: true };
                element.dispatchEvent(new DragEvent('dragover', { ...options, dataTransfer: data }));
                element.dispatchEvent(new DragEvent('drop', { ...options, dataTransfer: data }));
            }
            """);
        await Expect(page.GetByLabel("Attached files").GetByRole(AriaRole.Listitem)).ToHaveTextAsync("drop.txt");
        Assert.False(File.Exists(Path.Combine(workspace, "drop.txt")));
    }

    private sealed class GeneratedContent(long length) : HttpContent
    {
        protected override bool TryComputeLength(out long computed)
        {
            computed = length;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            var buffer = new byte[81920];
            Array.Fill(buffer, (byte)7);
            var left = length;
            while (left > 0)
            {
                var count = (int)Math.Min(left, buffer.Length);
                await stream.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                left -= count;
            }
        }
    }
}
