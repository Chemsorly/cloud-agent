using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using CloudAgent.Contracts;
using static CloudAgent.Runner.Tests.RunnerProcess;

namespace CloudAgent.Runner.Tests;

public sealed class WorkspaceTests
{
    private static async Task<(RunnerProcess, string Workspace)> StartAsync()
    {
        var runner = await RunnerProcess.StartAsync();
        await runner.UntilAsync(r => r.LookAsync().Result == 204 && Directory.Exists(Path.Combine(r.Drive, "workspace")));
        return (runner, Path.Combine(runner.Drive, "workspace"));
    }

    private static Task<HttpResponseMessage> GetAsync(RunnerProcess runner, string route, string path) =>
        runner.Http.GetAsync($"{route}?path={Uri.EscapeDataString(path)}").WaitAsync(TimeSpan.FromSeconds(10));

    private static Task<HttpResponseMessage> PutAsync(RunnerProcess runner, string path, byte[] content, bool replace = false) =>
        runner.Http.PutAsync($"{Routes.WorkspaceFile}?path={Uri.EscapeDataString(path)}{(replace ? "&replace=true" : "")}",
            new ByteArrayContent(content)).WaitAsync(TimeSpan.FromSeconds(10));

    private static void OpenFolder(string folder) => File.SetUnixFileMode(folder, (UnixFileMode)0b111_111_111);

    private static string PutRequest(string path, string extraHeaders = "") =>
        $"PUT {Routes.WorkspaceFile}?path={Uri.EscapeDataString(path)} HTTP/1.1\r\n" +
        $"Host: localhost\r\nAuthorization: Bearer {RunnerProcess.Key}\r\nContent-Type: application/octet-stream\r\n" +
        $"{extraHeaders}\r\n";

    private static async Task<string> RawStatusAsync(RunnerProcess runner, string request)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, new Uri(runner.Address).Port);
        await using var stream = tcp.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var reader = new StreamReader(stream, Encoding.ASCII);
        var status = await reader.ReadLineAsync(timeout.Token);
        Assert.NotNull(status);
        return status;
    }

    [Fact]
    public async Task Folders_and_files_can_be_read()
    {
        var (runner, workspace) = await StartAsync();
        await using var _ = runner;
        Directory.CreateDirectory(Path.Combine(workspace, "src/empty"));
        File.WriteAllText(Path.Combine(workspace, "src/ä b.txt"), "content");
        File.WriteAllText(Path.Combine(workspace, "a.md"), "# A");
        File.CreateSymbolicLink(Path.Combine(workspace, "inside"), "src/ä b.txt");

        var root = (await runner.Http.GetFromJsonAsync<Folder>($"{Routes.WorkspaceFolder}?path=", ContractJson.Options))!;
        Assert.Equal([("src", true, 0L), ("a.md", false, 3L), ("inside", false, 0L)], root.Items.Select(i => (i.Name, i.IsFolder, i.Size)));
        Assert.InRange(root.Drive!.Used, 1, root.Drive.Size);

        foreach (var path in new[] { "src/ä b.txt", "src/../src/./ä b.txt", "inside" })
            Assert.Equal("content", await (await GetAsync(runner, Routes.WorkspaceFile, path)).Content.ReadAsStringAsync());
        Assert.Equal("con", await runner.Http.GetStringAsync($"{Routes.WorkspaceFile}?path=inside&most=3"));

        using var archive = new ZipArchive(await (await GetAsync(runner, Routes.WorkspaceArchive, "")).Content.ReadAsStreamAsync());
        Assert.Equal(["a.md", "src/empty/", "src/ä b.txt"], archive.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));
        using var text = new StreamReader(archive.GetEntry("src/ä b.txt")!.Open());
        Assert.Equal("content", text.ReadToEnd());
    }

    [Fact]
    public async Task An_archive_has_no_names_that_lead_out_of_a_folder_on_Windows()
    {
        var (runner, workspace) = await StartAsync();
        await using var _ = runner;
        // Normal characters on Linux.
        Directory.CreateDirectory(Path.Combine(workspace, @"..\up"));
        File.WriteAllText(Path.Combine(workspace, @"..\up", @"..\..\start.bat"), "");

        using var archive = new ZipArchive(await (await GetAsync(runner, Routes.WorkspaceArchive, "")).Content.ReadAsStreamAsync());
        Assert.Equal(".._up/.._.._start.bat", Assert.Single(archive.Entries).FullName);
    }

    [Fact]
    public async Task Nothing_leads_out_of_the_workspace()
    {
        var (runner, workspace) = await StartAsync();
        await using var _ = runner;
        File.WriteAllText(Path.Combine(runner.Drive, "secret"), "outside");
        Directory.CreateDirectory(Path.Combine(runner.Drive, "workspace-2"));
        File.WriteAllText(Path.Combine(runner.Drive, "workspace-2/secret"), "outside");
        File.CreateSymbolicLink(Path.Combine(workspace, "file"), Path.Combine(runner.Drive, "secret"));
        File.CreateSymbolicLink(Path.Combine(workspace, "relative"), "../secret");
        File.CreateSymbolicLink(Path.Combine(workspace, "environment"), "/proc/self/environ");
        File.CreateSymbolicLink(Path.Combine(workspace, "broken"), "nowhere");
        Directory.CreateSymbolicLink(Path.Combine(workspace, "folder"), runner.Drive);
        using (var pipe = Process.Start("mkfifo", Path.Combine(workspace, "pipe")))
            pipe.WaitForExit();

        foreach (var path in new[]
                 {
                     "../secret", "/etc/passwd", "../../../../../etc/passwd", Path.Combine(runner.Drive, "secret"), "file", "relative", "environment",
                     "folder/secret", "../workspace-2/secret", "broken", "pipe", "missing", "a\0b", ""
                 })
            Assert.Equal((path, HttpStatusCode.NotFound), (path, (await GetAsync(runner, Routes.WorkspaceFile, path)).StatusCode));
        foreach (var path in new[] { "..", "../..", "folder", "../home", "../workspace-2" })
        {
            Assert.Equal((path, HttpStatusCode.NotFound), (path, (await GetAsync(runner, Routes.WorkspaceFolder, path)).StatusCode));
            Assert.Equal((path, HttpStatusCode.NotFound), (path, (await GetAsync(runner, Routes.WorkspaceArchive, path)).StatusCode));
        }
        // The rest of the folder still works, and an archive has none of it.
        Assert.Equal(HttpStatusCode.OK, (await GetAsync(runner, Routes.WorkspaceFolder, "")).StatusCode);
        using var archive = new ZipArchive(await (await GetAsync(runner, Routes.WorkspaceArchive, "")).Content.ReadAsStreamAsync());
        Assert.Empty(archive.Entries);

        // Not even when the workspace itself is replaced.
        Directory.Move(workspace, $"{workspace}-old");
        Directory.CreateSymbolicLink(workspace, "/etc");
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync(runner, Routes.WorkspaceFile, "passwd")).StatusCode);
    }

    [Fact]
    public async Task Attached_files_are_in_the_workspace_and_images_go_to_the_model()
    {
        await using var runner = await RunnerProcess.StartAsync();
        AttachedFile Attach(string name, string type, byte[] content)
        {
            var file = new AttachedFile(Guid.NewGuid(), name, type, content.Length);
            runner.Files[file.Id] = content;
            return file;
        }
        runner.Prompt("parts", Attach("image.png", "image/png", [1, 2, 3]), Attach("notes one.txt", "text/plain", "one"u8.ToArray()));
        runner.Prompt("", Attach("image.png", "image/png", [4]));
        runner.Prompt("parts", new AttachedFile(Guid.NewGuid(), "gone.txt", "text/plain", 1));

        var log = await runner.TurnsAsync(3);
        var folder = Path.Combine(runner.Drive, "workspace/attachments");
        var said = log.OfType<AgentText>().Select(t => t.Text.Split('\n')).ToList();
        Assert.Equal(
            [
                """{"type":"image","data":"AQID","mimeType":"image/png"}""",
                $$"""{"type":"resource_link","uri":"file://{{folder}}/image.png","name":"image.png","mimeType":"image/png","size":3}""",
                $$"""{"type":"resource_link","uri":"file://{{folder}}/notes%20one.txt","name":"notes one.txt","mimeType":"text/plain","size":3}"""
            ], said[0]);
        Assert.Contains("image-2.png", said[1][1]);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(Path.Combine(folder, "image.png")));
        Assert.Equal([4], File.ReadAllBytes(Path.Combine(folder, "image-2.png")));
        // The agent doesn't get a prompt that lacks something.
        Assert.Equal([TurnEnd.Done, TurnEnd.Done, TurnEnd.Failed], log.OfType<TurnEnded>().Select(e => e.Reason));
        Assert.Contains(log, e => e is DriveUsed { Percent: >= 0 and <= 100 });
    }

    [Fact]
    public async Task A_file_is_stored_and_never_replaced_without_asking()
    {
        var (runner, workspace) = await StartAsync();
        await using var _ = runner;
        var folder = Directory.CreateDirectory(Path.Combine(workspace, "dir")).FullName;
        OpenFolder(folder);
        Directory.CreateDirectory(Path.Combine(folder, "folder"));

        Assert.Equal(HttpStatusCode.NoContent, (await PutAsync(runner, "dir/a.txt", "one"u8.ToArray())).StatusCode);
        Assert.Equal("one", File.ReadAllText(Path.Combine(folder, "a.txt")));
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await PutAsync(runner, "dir/a.txt", "two"u8.ToArray())).StatusCode);
        Assert.Equal("one", File.ReadAllText(Path.Combine(folder, "a.txt")));
        Assert.Equal(HttpStatusCode.NoContent, (await PutAsync(runner, "dir/a.txt", "two"u8.ToArray(), replace: true)).StatusCode);
        Assert.Equal("two", File.ReadAllText(Path.Combine(folder, "a.txt")));

        Assert.Equal(HttpStatusCode.PreconditionFailed, (await PutAsync(runner, "dir/folder", "x"u8.ToArray())).StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await PutAsync(runner, "dir/folder", "x"u8.ToArray(), replace: true)).StatusCode);
        Assert.True(Directory.Exists(Path.Combine(folder, "folder")));

        var target = Path.Combine(runner.Drive, "target.txt");
        File.WriteAllText(target, "keep");
        var link = Path.Combine(folder, "link.txt");
        File.CreateSymbolicLink(link, target);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await PutAsync(runner, "dir/link.txt", "new"u8.ToArray())).StatusCode);
        Assert.Equal("keep", File.ReadAllText(target));
        Assert.Equal(HttpStatusCode.NoContent, (await PutAsync(runner, "dir/link.txt", "new"u8.ToArray(), replace: true)).StatusCode);
        Assert.Equal("new", File.ReadAllText(link));
        Assert.Null(new FileInfo(link).LinkTarget);
        Assert.Equal("keep", File.ReadAllText(target));
    }

    [Fact]
    public async Task Nothing_is_stored_outside_of_the_workspace()
    {
        var (runner, workspace) = await StartAsync();
        await using var _ = runner;
        var outside = Directory.CreateDirectory(Path.Combine(runner.Drive, "outside")).FullName;
        Directory.CreateSymbolicLink(Path.Combine(workspace, "link"), outside);

        foreach (var path in new[] { "../x", "/etc/x", "link/escape.txt", "missing/x", "", "..", "a\0b" })
            Assert.Equal((path, HttpStatusCode.NotFound), (path, (await PutAsync(runner, path, "x"u8.ToArray())).StatusCode));

        Assert.False(File.Exists(Path.Combine(runner.Drive, "x")));
        Assert.False(File.Exists(Path.Combine(workspace, "x")));
        Assert.False(File.Exists(Path.Combine(outside, "escape.txt")));
        Assert.False(File.Exists(Path.Combine(workspace, "etc/x")));
        Assert.False(Directory.Exists(Path.Combine(workspace, "etc")));
        Assert.False(File.Exists("/etc/x"));
        Assert.False(Directory.Exists("/etc/x"));
    }

    [Fact]
    public async Task A_broken_upload_leaves_nothing()
    {
        var (runner, workspace) = await StartAsync();
        await using var _ = runner;
        var folder = Directory.CreateDirectory(Path.Combine(workspace, "dir")).FullName;
        OpenFolder(folder);
        var uploads = Path.Combine(runner.Drive, ".cloud-agent", "uploads");
        {
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, new Uri(runner.Address).Port);
            var stream = tcp.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes(PutRequest("dir/partial.txt", "Content-Length: 1000000\r\n")));
            await stream.WriteAsync("partial"u8.ToArray());
            var clock = Stopwatch.StartNew();
            while (!(Directory.Exists(uploads) && Directory.EnumerateFiles(uploads).Any()) && clock.Elapsed < TimeSpan.FromSeconds(5))
                await Task.Delay(20);
            Assert.NotEmpty(Directory.EnumerateFiles(uploads));
        }
        var deadline = Stopwatch.StartNew();
        while ((Directory.EnumerateFiles(uploads).Any() || File.Exists(Path.Combine(folder, "partial.txt"))) && deadline.Elapsed < TimeSpan.FromSeconds(5))
            await Task.Delay(20);
        Assert.False(File.Exists(Path.Combine(folder, "partial.txt")));
        Assert.Empty(Directory.EnumerateFiles(uploads));
    }

    [Fact]
    public async Task A_file_that_does_not_fit_is_refused_at_once()
    {
        var (runner, workspace) = await StartAsync();
        await using var _ = runner;
        var status = await RawStatusAsync(runner, PutRequest("big", "Content-Length: 1000000000000000\r\n"));
        Assert.StartsWith("HTTP/1.1 507", status);
        Assert.False(File.Exists(Path.Combine(workspace, "big")));
    }

    [Fact]
    public async Task A_request_without_a_length_is_refused()
    {
        var (runner, workspace) = await StartAsync();
        await using var _ = runner;
        var status = await RawStatusAsync(runner, PutRequest("a.txt"));
        Assert.StartsWith("HTTP/1.1 411", status);
        Assert.False(File.Exists(Path.Combine(workspace, "a.txt")));
    }

    [Fact]
    public async Task Leftovers_from_a_lost_pod_are_deleted_when_the_runner_starts()
    {
        var runner = await RunnerProcess.StartAsync(r =>
        {
            var own = Directory.CreateDirectory(Path.Combine(r.Drive, ".cloud-agent"));
            var uploads = Directory.CreateDirectory(Path.Combine(own.FullName, "uploads"));
            File.WriteAllText(Path.Combine(uploads.FullName, "half"), "partial");
            OpenFolder(own.FullName);
            OpenFolder(uploads.FullName);
        });
        await using var _ = runner;
        await runner.UntilAsync(r => r.LookAsync().Result == 204 && Directory.Exists(Path.Combine(r.Drive, "workspace")));
        Assert.False(Directory.Exists(Path.Combine(runner.Drive, ".cloud-agent", "uploads")));
    }
}
