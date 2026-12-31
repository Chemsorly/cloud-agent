using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using CloudAgent.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

[assembly: System.Runtime.Versioning.SupportedOSPlatform("linux")]

namespace CloudAgent.Runner.Tests;

/// <summary>
/// A runner as its own process, with the scripted agent, a folder as its drive, and a stand-in for the API that can go away.
/// </summary>
internal sealed class RunnerProcess : IAsyncDisposable
{
    public const string Key = "key-of-the-session-0123456789";
    public const string AgentToken = "token-of-the-agent-0123456789";
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);
    private static int _lastPort = Random.Shared.Next(30_000, 31_500);

    private readonly WebApplication _api;
    private readonly int _apiPort = Interlocked.Increment(ref _lastPort);
    private readonly int _port = Interlocked.Increment(ref _lastPort);
    private readonly ConcurrentQueue<string> _output = new();
    private readonly Lock _lock = new();
    private readonly List<InboxItem> _inbox = [];
    private readonly List<EventData> _log = [];
    private readonly HashSet<(Guid, long)> _batches = [];
    private readonly HttpClient _look;
    private Process? _process;
    private long _item;
    private int _turns;

    private RunnerProcess()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.ListenAnyIP(_apiPort));
        builder.Services.ConfigureHttpJsonOptions(json => ContractJson.Configure(json.SerializerOptions));
        _api = builder.Build();
        _api.Use(async (context, next) =>
        {
            Assert.Equal($"Bearer {Key}", context.Request.Headers.Authorization.ToString());
            if (Away)
                context.Response.StatusCode = 503;
            else
                await next(context);
            // The worst case: everything was stored, only the answer doesn't arrive.
            if (Interlocked.CompareExchange(ref _loseAnswers, 0, 0) > 0 && context.Request.Path.Value!.EndsWith("batches"))
            {
                Interlocked.Decrement(ref _loseAnswers);
                context.Abort();
            }
        });
        _api.MapPost(Routes.RunnerStart, (RunnerStart start) =>
        {
            lock (_lock)
                Starts.Add(start.StartId);
            return new RunnerSession(Session, "claude", _turns, new Machine(1, 1, 1, 1, 1, false), Model);
        });
        _api.MapPost(Routes.RunnerBatches, (RunnerBatch batch) =>
        {
            lock (_lock)
            {
                if (Starts[^1] != batch.StartId)
                    return Results.Conflict();
                var refused = batch.Events.Select(e => e.Read()).OfType<TurnStarted>().Select(t => t.Prompt.Id).Where(Withdrawn.Contains);
                if (_batches.Add((batch.StartId, batch.Number)))
                {
                    _log.AddRange(batch.Events.Select(e => e.Read()!));
                    _turns = Math.Max(_turns, batch.Events.Max(e => e.Turn) ?? 0);
                    Draft = [.. batch.Draft.Select(e => e.Read()!)];
                    foreach (var started in batch.Events.Select(e => e.Read()).OfType<TurnStarted>())
                        _inbox.RemoveAll(i => i.Prompt?.Id == started.Prompt.Id);
                    _inbox.RemoveAll(i => batch.Handled!.Contains(i.Id));
                }
                return Results.Ok(new BatchResult([.. refused]));
            }
        });
        _api.MapGet(Routes.RunnerInbox, () =>
        {
            lock (_lock)
                return new Inbox([.. _inbox]);
        });
        _look = new HttpClient { BaseAddress = new Uri($"http://localhost:{_port}") };
        _look.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Key);
    }

    private int _loseAnswers;

    public Guid Session { get; } = Guid.NewGuid();
    public string Address => $"http://localhost:{_port}";
    public string Drive { get; } = Directory.CreateTempSubdirectory("drive-").FullName;
    public bool Away { get; set; }
    public ModelChoice? Model { get; set; }
    public List<Guid> Starts { get; } = [];
    public HashSet<Guid> Withdrawn { get; } = [];
    public IReadOnlyList<EventData> Draft { get; private set; } = [];

    public IReadOnlyList<EventData> Log
    {
        get
        {
            lock (_lock)
                return [.. _log];
        }
    }

    public static async Task<RunnerProcess> StartAsync(Action<RunnerProcess>? prepare = null)
    {
        var runner = new RunnerProcess();
        prepare?.Invoke(runner);
        await runner._api.StartAsync();
        runner.StartProcess();
        return runner;
    }

    public void LoseAnswers(int count) => Interlocked.Exchange(ref _loseAnswers, count);

    public void StartProcess()
    {
        var runner = Path.Combine(AppContext.BaseDirectory, "cloud-agent-runner.dll");
        // Like in the pod: a normal user. Root could read everything anyway.
        var info = Environment.IsPrivilegedProcess
            ? new ProcessStartInfo("setpriv", ["--reuid=1000", "--regid=1000", "--clear-groups", "dotnet", runner])
            : new ProcessStartInfo("dotnet", [runner]);
        if (Environment.IsPrivilegedProcess)
            File.SetUnixFileMode(Drive, (UnixFileMode)0b111_111_111);
        info.WorkingDirectory = Drive;
        info.RedirectStandardOutput = info.RedirectStandardError = true;
        foreach (var (name, value) in new Dictionary<string, string>
                 {
                     ["SESSION_ID"] = $"{Session}", ["API_URL"] = $"http://localhost:{_apiPort}", ["RUNNER_KEY"] = Key,
                     ["AGENT_COMMAND"] = $"dotnet {Path.Combine(AppContext.BaseDirectory, "CloudAgent.FakeAgent.dll")}",
                     ["DRIVE"] = Drive, ["RUNNER_PORT"] = $"{_port}", ["CLAUDE_CODE_OAUTH_TOKEN"] = AgentToken,
                     ["DOTNET_EnableDiagnostics"] = "0"
                 })
            info.Environment[name] = value;
        _process = Process.Start(info)!;
        _process.OutputDataReceived += (_, e) => _output.Enqueue(e.Data ?? "");
        _process.ErrorDataReceived += (_, e) => _output.Enqueue(e.Data ?? "");
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();
    }

    /// <summary>Everything the agent has said.</summary>
    public static string Text(IEnumerable<EventData> log) => string.Concat(log.OfType<AgentText>().Select(t => t.Text));

    /// <summary>Without warning, like a lost node.</summary>
    public async Task KillAsync()
    {
        _process!.Kill(entireProcessTree: true);
        await _process.WaitForExitAsync();
    }

    /// <summary>With SIGTERM, like Kubernetes.</summary>
    public async Task<int> EndAsync()
    {
        using var kill = Process.Start("kill", $"{_process!.Id}");
        await _process.WaitForExitAsync().WaitAsync(Timeout);
        return _process.ExitCode;
    }

    public Prompt Prompt(string text)
    {
        var prompt = new Prompt(Guid.NewGuid(), text);
        Put(new InboxItem(0, InboxKind.Prompt, Prompt: prompt));
        return prompt;
    }

    public void Put(InboxItem item)
    {
        lock (_lock)
            _inbox.Add(item with { Id = ++_item });
        _ = LookAsync();
    }

    public async Task<int?> LookAsync()
    {
        try
        {
            return (int)(await _look.PostAsync(Routes.Look, null)).StatusCode;
        }
        catch (HttpRequestException)
        {
            return null; // It is still starting, and looks by itself then.
        }
    }

    public async Task<IReadOnlyList<EventData>> UntilAsync(Func<RunnerProcess, bool> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!condition(this))
        {
            if (clock.Elapsed > Timeout)
                Assert.Fail($"Waited in vain. Log:\n{string.Join('\n', Log)}\nDraft:\n{string.Join('\n', Draft)}\nOutput:\n{string.Join('\n', _output)}");
            await Task.Delay(20);
        }
        return Log;
    }

    /// <summary>Waits for the end of this many turns.</summary>
    public Task<IReadOnlyList<EventData>> TurnsAsync(int count) => UntilAsync(r => r.Log.OfType<TurnEnded>().Count() >= count);

    public async ValueTask DisposeAsync()
    {
        if (_process is { HasExited: false })
            await KillAsync();
        _process?.Dispose();
        await _api.DisposeAsync();
        _look.Dispose();
        Directory.Delete(Drive, recursive: true);
    }
}
