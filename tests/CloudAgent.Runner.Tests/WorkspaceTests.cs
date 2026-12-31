using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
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
}
