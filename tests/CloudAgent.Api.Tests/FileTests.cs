using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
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
        using (var refused = new HttpRequestMessage(HttpMethod.Put, $"{Routes.For(Routes.File, Guid.NewGuid())}?name=a.txt")
        {
            Content = new UnreadableContent(),
            Headers = { ExpectContinue = true }
        })
            Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await session.Browser.SendAsync(refused)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, await StoreAsync(session, ten, new byte[10]));

        var other = await api.NewSessionAsync();
        Assert.Equal(HttpStatusCode.NoContent, await StoreAsync(other, Guid.NewGuid(), new byte[1]));
    }

    private sealed class UnreadableContent : HttpContent
    {
        public UnreadableContent() => Headers.ContentLength = 1;

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            throw new InvalidOperationException("The body must not be read.");

        protected override bool TryComputeLength(out long length) => (length = 1) > 0;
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
}
