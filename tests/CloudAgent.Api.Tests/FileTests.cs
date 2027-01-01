using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using CloudAgent.Contracts;
using CloudAgent.TestHost;

namespace CloudAgent.Api.Tests;

[Collection(nameof(ApiFixture))]
public sealed class FileTests(ApiFixture api)
{
    private static async Task<HttpStatusCode> StoreAsync(TestSession session, Guid id, byte[] content, string name = "a.txt", string type = "text/plain") =>
        (await session.Browser.PutAsync($"{Routes.For(Routes.File, id)}?name={Uri.EscapeDataString(name)}",
            new ByteArrayContent(content) { Headers = { ContentType = new MediaTypeHeaderValue(type) } })).StatusCode;

    private static Task<HttpResponseMessage> SendAsync(TestSession session, params AttachedFile[] files) =>
        session.Browser.PostAsJsonAsync(Routes.For(Routes.Prompts, session.Id), new Prompt(Guid.NewGuid(), "", files), ContractJson.Options);

    [Fact]
    public async Task A_file_reaches_the_runner_of_its_session_and_nobody_else()
    {
        var (session, other) = (await api.NewSessionAsync(), await api.NewSessionAsync());
        var (id, content) = (Guid.NewGuid(), Enumerable.Range(0, 1_000_000).Select(i => (byte)i).ToArray());
        Assert.Equal(HttpStatusCode.NoContent, await StoreAsync(session, id, content, "../../x/notes ä.txt"));
        // Again, because the answer got lost.
        Assert.Equal(HttpStatusCode.NoContent, await StoreAsync(session, id, content, "notes ä.txt"));

        // Nobody has sent it yet.
        var forRunner = Routes.For(Routes.RunnerFile, session.Id, id);
        Assert.Equal(HttpStatusCode.NotFound, (await session.Runner.GetAsync(forRunner)).StatusCode);
        // The browser may claim what it wants about the file.
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(session, new AttachedFile(id, "/etc/passwd", "image/png", 5))).StatusCode);
        Assert.Equal([new AttachedFile(id, "notes ä.txt", "text/plain", content.Length)], (await session.InboxAsync()).Last().Prompt!.Files!);
        Assert.Equal(content, await session.Runner.GetByteArrayAsync(forRunner));
        Assert.Equal(content, await session.Browser.GetByteArrayAsync(Routes.For(Routes.File, id)));

        Assert.Equal(HttpStatusCode.NotFound, (await other.Browser.GetAsync(Routes.For(Routes.File, id))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.Runner.GetAsync(Routes.For(Routes.RunnerFile, other.Id, id))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await SendAsync(other, new AttachedFile(id, "a", "b", 1))).StatusCode);
    }

    [Fact]
    public async Task Too_large_and_missing_files_are_refused()
    {
        var session = await api.NewSessionAsync();
        Assert.Equal(HttpStatusCode.NoContent, await StoreAsync(session, Guid.NewGuid(), new byte[AttachedFile.MostBytes]));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, await StoreAsync(session, Guid.NewGuid(), new byte[AttachedFile.MostBytes + 1]));
        var answer = await SendAsync(session, new AttachedFile(Guid.NewGuid(), "a", "b", 1));
        Assert.Equal((HttpStatusCode.BadRequest, "An attached file is not there any more. Attach it again."),
            (answer.StatusCode, await answer.Content.ReadAsStringAsync()));
    }

    [Fact]
    public async Task All_files_of_one_person_together_have_a_limit()
    {
        var session = await api.NewSessionAsync();
        Assert.Equal(HttpStatusCode.NoContent, await StoreAsync(session, Guid.NewGuid(), "small"u8.ToArray()));
        await session.SqlAsync($"update files set size = {AttachedFile.MostBytesTogether - 10} where owner = (select owner from sessions where id = $1)");

        var ten = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.NoContent, await StoreAsync(session, ten, new byte[10]));
        await AssertRefusedWithoutReadingBodyAsync(session.User, Guid.NewGuid());
        Assert.Equal(HttpStatusCode.NoContent, await StoreAsync(session, ten, new byte[10]));

        var other = await api.NewSessionAsync();
        Assert.Equal(HttpStatusCode.NoContent, await StoreAsync(other, Guid.NewGuid(), new byte[1]));
    }

    /// <summary>Sends a Content-Length and no body: a read would wait for it instead of answering.</summary>
    private async Task AssertRefusedWithoutReadingBodyAsync(string user, Guid id)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, api.Replicas[0].PublicPort);
        await using var stream = tcp.GetStream();
        var request = $"PUT {Routes.For(Routes.File, id)}?name=a.txt HTTP/1.1\r\n" +
            $"Host: localhost:{api.Replicas[0].PublicPort}\r\n" +
            $"{Routes.OwnHeader}: 1\r\n{TestLogin.Header}: {user}\r\n" +
            "Content-Length: 1\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var reader = new StreamReader(stream, Encoding.ASCII);
        var statusLine = await reader.ReadLineAsync(timeout.Token);
        Assert.NotNull(statusLine);
        Assert.StartsWith("HTTP/1.1 413", statusLine);
    }

    [Theory, InlineData("a.html", "text/html"), InlineData("a.svg", "image/svg+xml"), InlineData("a.png", "text/html")]
    public async Task A_file_is_never_a_page(string name, string type)
    {
        var session = await api.NewSessionAsync();
        var id = Guid.NewGuid();
        await StoreAsync(session, id, "<script>alert(1)</script>"u8.ToArray(), name, type);
        var answer = await session.Browser.GetAsync(Routes.For(Routes.File, id));
        var isImage = name == "a.png";
        Assert.Equal(isImage ? "image/png" : "application/octet-stream", $"{answer.Content.Headers.ContentType}");
        Assert.Equal(isImage ? "inline" : "attachment", answer.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal("nosniff", answer.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Contains("sandbox", answer.Headers.GetValues("Content-Security-Policy").Single());
    }

    [Fact]
    public async Task Files_of_a_sleeping_session_have_to_wait_until_it_is_awake()
    {
        var session = await api.NewSessionAsync();
        var folder = $"{Routes.For(Routes.SessionFolder, session.Id)}?path=";
        Assert.Equal(HttpStatusCode.Conflict, (await session.Browser.GetAsync(folder)).StatusCode);

        await session.SqlAsync("update sessions set awake = false, runner_start = null where id = $1");
        Assert.Equal(HttpStatusCode.NoContent, await session.BrowserAsync(HttpMethod.Post, Routes.For(Routes.Wake, session.Id)));
        Assert.Equal(SessionState.Starting, (await session.InfoAsync()).State);

        var stranger = await api.NewSessionAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.Browser.GetAsync(folder)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, await stranger.BrowserAsync(HttpMethod.Post, Routes.For(Routes.Wake, session.Id)));
    }

    [Fact]
    public async Task An_upload_to_a_session_without_a_runner_is_refused()
    {
        var session = await api.NewSessionAsync(start: false);
        var address = $"{Routes.For(Routes.SessionFile, session.Id)}?path=a.txt";
        Assert.Equal(HttpStatusCode.Conflict,
            (await session.Browser.PutAsync(address, new ByteArrayContent("abc"u8.ToArray()))).StatusCode);
    }

    [Fact]
    public async Task An_upload_to_a_session_of_somebody_else_is_not_found()
    {
        var session = await api.NewSessionAsync();
        using var stranger = api.Replicas[0].Browser("stranger");
        var address = $"{Routes.For(Routes.SessionFile, session.Id)}?path=a.txt";
        Assert.Equal(HttpStatusCode.NotFound,
            (await stranger.PutAsync(address, new ByteArrayContent("abc"u8.ToArray()))).StatusCode);
    }

    [Fact]
    public async Task An_upload_without_a_length_is_refused()
    {
        var session = await api.NewSessionAsync();
        await session.SqlAsync("update sessions set runner_url = 'http://127.0.0.1:1' where id = $1");
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, api.Replicas[0].PublicPort);
        await using var stream = tcp.GetStream();
        var request = $"PUT {Routes.For(Routes.SessionFile, session.Id)}?path=a.txt HTTP/1.1\r\n" +
            $"Host: localhost:{api.Replicas[0].PublicPort}\r\n" +
            $"{Routes.OwnHeader}: 1\r\n{TestLogin.Header}: {session.User}\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var reader = new StreamReader(stream, Encoding.ASCII);
        var statusLine = await reader.ReadLineAsync(timeout.Token);
        Assert.NotNull(statusLine);
        Assert.StartsWith("HTTP/1.1 411", statusLine);
    }

    [Fact]
    public async Task Upload_answers_from_the_runner_are_passed_on()
    {
        var session = await api.NewSessionAsync();
        var runner = new StubRunner();
        await runner.StartAsync();
        try
        {
            await session.SqlAsync($"update sessions set runner_url = '{runner.Address}' where id = $1");
            var address = $"{Routes.For(Routes.SessionFile, session.Id)}?path=dir/a.txt";
            foreach (var (status, expected) in new[]
                     {
                         (204, HttpStatusCode.NoContent), (404, HttpStatusCode.NotFound),
                         (412, HttpStatusCode.PreconditionFailed), (507, HttpStatusCode.InsufficientStorage),
                         (405, HttpStatusCode.ServiceUnavailable), (500, HttpStatusCode.ServiceUnavailable)
                     })
            {
                runner.Status = status;
                using var answer = await session.Browser.PutAsync(address, new ByteArrayContent("abc"u8.ToArray()));
                Assert.Equal((status, expected), (status, answer.StatusCode));
            }
            Assert.NotEmpty(runner.Requests);
            Assert.All(runner.Requests, request =>
            {
                Assert.Equal("PUT", request.Method);
                Assert.Equal($"/workspace/file?path={Uri.EscapeDataString("dir/a.txt")}", request.Path);
                Assert.Equal($"Bearer {TestSession.Key(session.Id)}", request.Authorization);
                Assert.Equal("100-continue", request.Expect);
                Assert.Equal(3, request.ContentLength);
            });
        }
        finally
        {
            await runner.DisposeAsync();
        }
        using var failed = await session.Browser.PutAsync(
            $"{Routes.For(Routes.SessionFile, session.Id)}?path=dir/a.txt", new ByteArrayContent("abc"u8.ToArray()));
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
    }
}
