using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CloudAgent.Acp.Tests;

/// <summary>The client against a real process: the fake agent, started like any tool.</summary>
public sealed class AcpClientTests : IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    private readonly TestUser _user = new();
    private readonly ConcurrentQueue<AcpUpdate> _updates = new();
    private readonly string _recording = Path.Combine(Path.GetTempPath(), $"acp-{Guid.NewGuid():N}.jsonl");
    private readonly List<string> _log = [];
    private AcpRecorder _recorder = null!;
    private AcpClient _client = null!;

    public Task InitializeAsync()
    {
        _recorder = new AcpRecorder(_recording, ["top-secret"]);
        _client = Start();
        _client.Updated += _updates.Enqueue;
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await _client.DisposeAsync();
        _recorder.Dispose();
        File.Delete(_recording);
    }

    private AcpClient Start(params string[] arguments) => AcpClient.Start(
        new AcpLaunch("dotnet", [Path.Combine(AppContext.BaseDirectory, "CloudAgent.FakeAgent.dll"), .. arguments]),
        _user, _recorder, line => { lock (_log) _log.Add(line); });

    private Task<string> PromptAsync(string text) =>
        _client.PromptAsync("s1", [AcpContent.Text(text)]).WaitAsync(Timeout);

    private string AllText() => string.Concat(_updates
        .Where(u => u.Kind == "agent_message_chunk")
        .Select(u => u.Content.GetProperty("content").GetProperty("text").GetString()));

    [Fact]
    public async Task Initialize_and_new_session()
    {
        var info = await _client.InitializeAsync("test", "1").WaitAsync(Timeout);
        var (id, _) = await _client.NewSessionAsync("/w").WaitAsync(Timeout);

        Assert.Equal(("fake", "1.0"), (info.Name, info.Version));
        Assert.True(info.CanLoadSession);
        Assert.True(info.AcceptsImages);
        Assert.Equal(["fake-login"], info.AuthMethods);
        Assert.True(info.Raw.GetProperty("futureField").GetBoolean());
        Assert.Equal("s1", id);
    }

    [Fact]
    public async Task Another_protocol_version_is_refused()
    {
        await using var client = Start("--v2");

        await Assert.ThrowsAsync<NotSupportedException>(() => client.InitializeAsync("test", "1").WaitAsync(Timeout));
    }

    [Fact]
    public async Task All_updates_arrive_in_order_before_the_prompt_completes()
    {
        var stop = await PromptAsync("text");

        // No waiting here: whatever is missing now was handled too late.
        Assert.Equal("end_turn", stop);
        Assert.Equal(string.Concat(Enumerable.Range(0, 200).Select(i => $"{i} ")), AllText());
    }

    [Fact]
    public async Task A_tool_call_keeps_its_diff()
    {
        await PromptAsync("tool");

        var diff = _updates.Single(u => u.Kind == "tool_call_update").Content.GetProperty("content")[0];
        Assert.Equal("a\nb", diff.GetProperty("oldText").GetString());
        Assert.Equal("a\nc", diff.GetProperty("newText").GetString());
    }

    [Fact]
    public async Task A_permission_request_is_answered_with_the_chosen_option()
    {
        _user.Permission = _ => Task.FromResult<string?>("yes");

        await PromptAsync("permission");

        Assert.Equal("""{"outcome":"selected","optionId":"yes"}""", AllText());
    }

    [Fact]
    public async Task A_question_is_answered_with_the_filled_form()
    {
        JsonElement asked = default;
        _user.Question = (request, _) =>
        {
            asked = request;
            return Task.FromResult<JsonObject?>(new JsonObject { ["choice"] = "green" });
        };

        await PromptAsync("question");

        Assert.Equal("Which one?", asked.GetProperty("message").GetString());
        Assert.Equal("""{"action":"accept","content":{"choice":"green"}}""", AllText());
    }

    [Fact]
    public async Task Cancelling_a_turn_ends_it_and_the_next_one_works()
    {
        var turn = PromptAsync("slow");
        await UntilAsync(() => !_updates.IsEmpty);

        await _client.CancelAsync("s1");

        Assert.Equal("cancelled", await turn);
        Assert.Equal("end_turn", await PromptAsync("text"));
    }

    [Fact]
    public async Task Cancelling_a_turn_dismisses_its_open_question()
    {
        var open = new TaskCompletionSource();
        _user.Question = async (_, ct) =>
        {
            open.SetResult();
            await Task.Delay(System.Threading.Timeout.Infinite, ct);
            return null;
        };
        var turn = PromptAsync("question");
        await open.Task.WaitAsync(Timeout);

        await _client.CancelAsync("s1");

        Assert.Equal("cancelled", await turn);
        Assert.Equal("""{"action":"cancel"}""", AllText());
    }

    [Fact]
    public async Task Unknown_messages_and_text_on_stdout_do_no_harm()
    {
        var others = new ConcurrentQueue<string>();
        _client.OtherNotification += (method, _) => others.Enqueue(method);

        var stop = await PromptAsync("unknown");

        Assert.Equal("end_turn", stop);
        Assert.Equal(["_fake/news"], others);
        Assert.Contains(_updates, u => u.Kind == "something_new");
        Assert.Equal("-32601", AllText()); // The agent's own request got a proper refusal.
    }

    [Fact]
    public async Task An_option_is_set()
    {
        var answer = await _client.SetOptionAsync("s1", "model", "small").WaitAsync(Timeout);

        Assert.Equal("small", answer.GetProperty("configOptions")[0].GetProperty("currentValue").GetString());
    }

    [Fact]
    public async Task Loading_a_session_replays_its_history()
    {
        await _client.LoadSessionAsync("s1", "/w").WaitAsync(Timeout);

        Assert.Equal(["user_message_chunk", "agent_message_chunk"], _updates.Select(u => u.Kind));
    }

    [Fact]
    public async Task An_error_answer_carries_its_code()
    {
        var missing = await Assert.ThrowsAsync<AcpErrorException>(() => _client.LoadSessionAsync("s9", "/w").WaitAsync(Timeout));
        var login = await Assert.ThrowsAsync<AcpErrorException>(() => PromptAsync("login"));

        Assert.Equal(-32002, missing.Code);
        Assert.Equal(AcpErrorCodes.AuthRequired, login.Code);
    }

    [Fact]
    public async Task A_crash_fails_the_running_prompt_and_every_later_one()
    {
        await Assert.ThrowsAsync<AcpClosedException>(() => PromptAsync("crash"));
        await Assert.ThrowsAsync<AcpClosedException>(() => PromptAsync("text"));
    }

    [Fact]
    public async Task A_second_prompt_during_a_turn_is_refused()
    {
        var turn = PromptAsync("slow");

        await Assert.ThrowsAsync<InvalidOperationException>(() => PromptAsync("text"));

        await UntilAsync(() => !_updates.IsEmpty);
        await _client.CancelAsync("s1");
        await turn;
    }

    [Fact]
    public async Task The_recording_has_every_line_as_it_was_and_no_secrets()
    {
        await _client.InitializeAsync("test", "1").WaitAsync(Timeout);
        await PromptAsync("unknown top-secret");

        // Read while the tool still runs: a killed container must leave a complete file.
        using var file = new StreamReader(new FileStream(_recording, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        var text = await file.ReadToEndAsync();
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonDocument.Parse(l).RootElement).ToList();

        Assert.Equal("initialize", lines[0].GetProperty("msg").GetProperty("method").GetString());
        Assert.Equal("client", lines[0].GetProperty("dir").GetString());
        Assert.Equal("agent", lines[1].GetProperty("dir").GetString());
        Assert.True(lines[1].GetProperty("msg").GetProperty("result").GetProperty("futureField").GetBoolean());
        Assert.Contains(lines, l => l.TryGetProperty("text", out var t) && t.GetString() == "this is not JSON");
        Assert.DoesNotContain("top-secret", text);
        Assert.Contains("<hidden>", text);
    }

    [Fact]
    public async Task The_tools_log_is_passed_on()
    {
        await _client.InitializeAsync("test", "1").WaitAsync(Timeout);

        await UntilAsync(() => { lock (_log) return _log.Contains("fake agent started"); });
        lock (_log)
            Assert.Contains("fake agent started", _log);
    }

    private static async Task UntilAsync(Func<bool> condition)
    {
        using var cts = new CancellationTokenSource(Timeout);
        while (!condition())
            await Task.Delay(10, cts.Token);
    }

    private sealed class TestUser : IAcpUser
    {
        public Func<JsonElement, Task<string?>> Permission { get; set; } = _ => throw new InvalidOperationException("Not expected");

        public Func<JsonElement, CancellationToken, Task<JsonObject?>> Question { get; set; } =
            (_, _) => throw new InvalidOperationException("Not expected");

        public Task<string?> ChoosePermissionAsync(JsonElement request, CancellationToken ct) => Permission(request);

        public Task<JsonObject?> AnswerQuestionAsync(JsonElement request, CancellationToken ct) => Question(request, ct);
    }
}
