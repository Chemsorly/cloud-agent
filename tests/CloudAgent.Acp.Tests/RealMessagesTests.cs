using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace CloudAgent.Acp.Tests;

/// <summary>Every message in <c>tests/acp-messages</c> gets through the client.</summary>
public sealed class RealMessagesTests
{
    private static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "acp-messages");

    public static TheoryData<string> Files() =>
        [.. Directory.GetFiles(Folder, "*.jsonl", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(Folder, f))];

    [Theory, MemberData(nameof(Files))]
    public async Task Every_message_arrives(string file)
    {
        var lines = await File.ReadAllLinesAsync(Path.Combine(Folder, file));
        // Answers belong to a request, and there is none here. They only must not disturb.
        var expected = lines.Select(l => JsonDocument.Parse(l).RootElement)
            .Where(m => m.TryGetProperty("method", out _))
            .Select(m => m.GetProperty("params").TryGetProperty("update", out var update)
                ? update.GetProperty("sessionUpdate").GetString()!
                : m.GetProperty("method").GetString()!)
            .ToList();

        var arrived = Channel.CreateUnbounded<string>();
        await using var agent = new AnonymousPipeServerStream(PipeDirection.Out);
        await using var fromAgent = new AnonymousPipeClientStream(PipeDirection.In, agent.ClientSafePipeHandle);
        await using var client = new AcpClient(fromAgent, new MemoryStream(), new User(arrived.Writer));
        client.Updated += update => arrived.Writer.TryWrite(update.Kind);
        client.OtherNotification += (method, _) => arrived.Writer.TryWrite(method);

        await using (var writer = new StreamWriter(agent))
            foreach (var line in lines)
                await writer.WriteLineAsync(line);

        // Questions are handled beside the other messages, so they may arrive after the end.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var actual = new List<string>();
        while (actual.Count < expected.Count)
            actual.Add(await arrived.Reader.ReadAsync(timeout.Token));
        await client.Completion.WaitAsync(timeout.Token);

        Assert.Equal(expected.Order(), actual.Order());
        Assert.False(arrived.Reader.TryRead(out _));
    }

    private sealed class User(ChannelWriter<string> arrived) : IAcpUser
    {
        public Task<string?> ChoosePermissionAsync(JsonElement request, CancellationToken ct) =>
            throw new InvalidOperationException("None of the messages asks for permission.");

        public Task<JsonObject?> AnswerQuestionAsync(JsonElement request, CancellationToken ct)
        {
            arrived.TryWrite("elicitation/create");
            return Task.FromResult<JsonObject?>(null);
        }
    }
}
