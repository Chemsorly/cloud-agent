using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using CloudAgent.Acp;

namespace CloudAgent.AcpProbe;

/// <summary>What a finished turn produced.</summary>
internal sealed record Turn(string Stop, string Text, IReadOnlyList<AcpUpdate> Updates);

/// <summary>What must survive the container, stored on the drive.</summary>
internal sealed record SavedSession(string SessionId, List<string> Prompts, string FirstAnswer, int ToolCalls);

/// <summary>One tool process, a recording per scenario and the list of results.</summary>
internal sealed class Probe : IAsyncDisposable, IAcpTrace
{
    public static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan TurnTimeout = TimeSpan.FromSeconds(180);

    private readonly Lock _lock = new();
    private readonly List<AcpUpdate> _updates = [];
    private readonly string _recordings;
    private AcpRecorder _recorder;

    public Probe(Tool tool, string phase)
    {
        Tool = tool;
        Workspace = Environment.GetEnvironmentVariable("PROBE_WORKSPACE") ?? "/drive/workspace";
        _recordings = Environment.GetEnvironmentVariable("PROBE_RECORDINGS") ?? "/recordings";
        _recorder = NewRecorder($"{phase}-connect");
        Client = AcpClient.Start(
            tool.Launch with { WorkingDirectory = Workspace }, User, this,
            line => { if (Environment.GetEnvironmentVariable("PROBE_LOG") is not null) Console.Error.WriteLine($"[{tool.Name}] {line}"); });
        Client.Updated += update => { lock (_lock) _updates.Add(update); };
        Client.OtherNotification += (method, parameters) => { lock (_lock) Notifications.Add((method, parameters)); };
    }

    public Tool Tool { get; }

    public string Workspace { get; }

    public AcpClient Client { get; }

    public ProbeUser User { get; } = new();

    public List<(string Method, JsonElement Parameters)> Notifications { get; } = [];

    public bool Failed { get; private set; }

    void IAcpTrace.Record(AcpDirection direction, string line)
    {
        lock (_lock)
            _recorder.Record(direction, line);
    }

    private AcpRecorder NewRecorder(string name) =>
        new(Path.Combine(_recordings, $"{name}.jsonl"), Tool.Secrets());

    /// <summary>Runs a scenario with its own recording. It passes unless it throws, and returns what is worth noting.</summary>
    public async Task<bool> ScenarioAsync(string name, Func<Task<string>> run)
    {
        lock (_lock)
        {
            _recorder.Dispose();
            _recorder = NewRecorder(name);
        }

        var clock = Stopwatch.StartNew();
        bool passed;
        string note;
        try
        {
            note = await run();
            passed = true;
        }
        catch (Exception ex)
        {
            note = $"{ex.GetType().Name}: {ex.Message}";
            passed = false;
            Failed = true;
        }

        Console.WriteLine($"{(passed ? "PASS" : "FAIL")} {name} ({clock.Elapsed.TotalSeconds:0.0} s) {note}");
        await File.AppendAllTextAsync(Path.Combine(_recordings, "results.jsonl"), new JsonObject
        {
            ["scenario"] = name, ["passed"] = passed, ["seconds"] = Math.Round(clock.Elapsed.TotalSeconds, 1), ["note"] = note
        }.ToJsonString() + "\n");
        return passed;
    }

    public int Mark()
    {
        lock (_lock)
            return _updates.Count;
    }

    public List<AcpUpdate> Since(int mark)
    {
        lock (_lock)
            return _updates[mark..];
    }

    public Task<Turn> TurnAsync(string sessionId, string prompt) => TurnAsync(sessionId, [AcpContent.Text(prompt)]);

    public async Task<Turn> TurnAsync(string sessionId, IEnumerable<JsonObject> content)
    {
        var mark = Mark();
        var stop = await Client.PromptAsync(sessionId, content).WaitAsync(TurnTimeout);
        var updates = Since(mark);
        return new Turn(stop, TextOf(updates, "agent_message_chunk"), updates);
    }

    public async Task<string> NewSessionAsync()
    {
        var (sessionId, _) = await Client.NewSessionAsync(Workspace).WaitAsync(CallTimeout);
        if (Tool.Model is { } model)
            await Client.SetOptionAsync(sessionId, "model", model).WaitAsync(CallTimeout);
        return sessionId;
    }

    /// <summary>Waits until the running turn has started a tool call, plus a moment for the command to start.</summary>
    public async Task ToolCallStartedAsync(int mark)
    {
        using var cts = new CancellationTokenSource(TurnTimeout);
        while (Since(mark).All(u => u.Kind != "tool_call"))
            await Task.Delay(100, cts.Token);
        await Task.Delay(TimeSpan.FromSeconds(4), cts.Token);
    }

    public static string TextOf(IEnumerable<AcpUpdate> updates, string kind) => string.Concat(updates
        .Where(u => u.Kind == kind && u.Content.TryGetProperty("content", out var c) && c.TryGetProperty("text", out _))
        .Select(u => u.Content.GetProperty("content").GetProperty("text").GetString()));

    public static int ToolCalls(IEnumerable<AcpUpdate> updates) => updates
        .Where(u => u.Kind == "tool_call").Select(u => u.Content.GetProperty("toolCallId").GetString()).Distinct().Count();

    public void Save(string name, SavedSession session)
    {
        Directory.CreateDirectory("/drive/probe");
        File.WriteAllText($"/drive/probe/{name}.json", JsonSerializer.Serialize(session));
    }

    public SavedSession Restore(string name) =>
        JsonSerializer.Deserialize<SavedSession>(File.ReadAllText($"/drive/probe/{name}.json"))!;

    public static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    public async ValueTask DisposeAsync()
    {
        await Client.DisposeAsync();
        lock (_lock)
            _recorder.Dispose();
    }
}
