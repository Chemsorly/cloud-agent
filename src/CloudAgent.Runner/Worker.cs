using System.Runtime.InteropServices;
using CloudAgent.Acp;
using CloudAgent.Contracts;
using CloudAgent.Runner.Agents;

namespace CloudAgent.Runner;

/// <summary>Takes what is in the inbox, and runs one turn after the other.</summary>
internal sealed class Worker(
    RunnerSettings settings, ApiClient api, Workspace workspace, IHostApplicationLifetime lifetime, ILoggerFactory loggers, TimeProvider time)
    : BackgroundService
{
    private const long RawMessages = 20_000_000;
    private const int ShortestSecret = 8;
    private static readonly TimeSpan OldApiPause = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan LookAnyway = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StopPatience = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan Farewell = TimeSpan.FromSeconds(20);

    private static string Architecture => RuntimeInformation.ProcessArchitecture switch
    {
        System.Runtime.InteropServices.Architecture.X64 => "amd64",
        var other => $"{other}".ToLowerInvariant()
    };

    private readonly ILogger _logger = loggers.CreateLogger<Worker>();
    private readonly SemaphoreSlim _look = new(0, 1);
    private readonly HashSet<long> _seen = [];

    /// <summary>There may be something in the inbox.</summary>
    public void Look()
    {
        try
        {
            _look.Release();
        }
        catch (SemaphoreFullException)
        {
            // It is about to look anyway.
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await RunAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The normal end.
        }
        catch (Exception ex)
        {
            // Kubernetes starts the container again, and the API then sees that a turn was interrupted.
            _logger.LogCritical(ex, "The runner can't go on");
            Environment.ExitCode = 1;
            lifetime.StopApplication();
        }
    }

    private async Task RunAsync(CancellationToken stopping)
    {
        if (Directory.Exists(settings.Uploads))
            Directory.Delete(settings.Uploads, recursive: true);
        foreach (var folder in new[] { settings.Home, settings.Workspace, settings.Own })
            Directory.CreateDirectory(folder);

        var startId = Guid.NewGuid();
        var start = new RunnerStart(startId, "1", Architecture, TakesLogin: true);
        var session = await api.StartAsync(start, stopping);
        // During an update an older API can answer, which doesn't know yet that the login comes from it.
        while (session.Login is null)
        {
            _logger.LogWarning("The API is older than this runner and has no login for it, asking again");
            await Task.Delay(OldApiPause, time, stopping);
            session = await api.StartAsync(start, stopping);
        }
        var mapping = AgentMapping.For(session.Agent);
        var user = session.Settings ?? UserSettings.Empty;
        mapping.WriteSettings(settings.Home, session.Login);
        var environment = EnvironmentText.For(session, settings, RuntimeInformation.OSDescription, Architecture, TimeZoneInfo.Local.Id);
        // An agent whose system prompt can't be extended reads it with its rules.
        if (EnvironmentText.ForServers(user) is { } servers && mapping.AddToSystemPrompt(servers) is null)
            environment += $"\n{servers}\n";
        mapping.WriteRules(settings.Home, environment, user.Instructions);
        // The longest first, in case one is a part of another. Short values would hide harmless text.
        string[] secrets =
        [
            .. session.Login.Select(v => v.Value).Concat(session.Login.SelectMany(mapping.SecretsIn))
                .Concat(user.Variables.Concat(user.Servers.SelectMany(s => s.Values ?? [])).Where(v => v.IsPlain != true)
                    .SelectMany(v => new[] { v.Value, v.Token() }))
                .Append(settings.Key).OfType<string>().Distinct().Where(s => s.Length >= ShortestSecret).OrderByDescending(s => s.Length)
        ];

        var chat = new Chat(mapping, time);
        var pictures = new Pictures(api, workspace, settings, loggers.CreateLogger<Pictures>());
        var sender = new Sender(api, chat, pictures, startId, secrets);
        using var recorder = new AcpRecorder(Path.Combine(settings.Own, "acp.jsonl"), secrets, time, RawMessages);
        await using var agent = new AgentSession(settings, mapping, user, new Attachments(api, settings), chat, recorder, session.Login, loggers.CreateLogger<AgentSession>());
        agent.ChooseModel(session.Model);

        // Goes on after "stopping": the last entries are still to be sent.
        using var sending = new CancellationTokenSource();
        var sent = sender.RunAsync(sending.Token);
        var worked = WorkAsync(session.LastTurn, chat, sender, agent, stopping);
        try
        {
            // Neither ends without a reason.
            await await Task.WhenAny(sent, worked);
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
            chat.EndTurn(TurnEnd.Interrupted);
            using var patience = new CancellationTokenSource(Farewell);
            // The API refuses when it has put the session to sleep. It then knows all it needs.
            await Task.WhenAny(sender.FlushAsync(patience.Token), sent);
            throw;
        }
        finally
        {
            await sending.CancelAsync();
        }
    }

    private async Task WorkAsync(int turn, Chat chat, Sender sender, AgentSession agent, CancellationToken ct)
    {
        // Now, not with the first prompt: that saves time, and the models become known. An error shows again with the prompt.
        _ = agent.StartAsync(ct).ContinueWith(
            t => _logger.LogWarning(t.Exception, "The agent doesn't start"), TaskContinuationOptions.OnlyOnFaulted);

        Turn? running = null;
        while (true)
        {
            chat.ReportDrive(workspace.DriveUsed());
            var inbox = await api.ReadInboxAsync(ct);
            foreach (var item in inbox.Items.Where(i => i.Kind != InboxKind.Prompt && _seen.Add(i.Id)))
            {
                switch (item)
                {
                    case { Answer: { } answer }:
                        agent.Answer(answer);
                        break;
                    case { Model: { } model }:
                        agent.ChooseModel(model);
                        break;
                    case { Kind: InboxKind.Stop } when item.Turn == turn && running is { Done.IsCompleted: false } current:
                        _ = StopTurnAsync(current, agent, ct);
                        break;
                    case { Kind: InboxKind.Unknown }:
                        _logger.LogWarning("Unknown inbox item {Id}", item.Id);
                        break;
                }
                sender.MarkHandled(item.Id);
            }

            if (running is null or { Done.IsCompleted: true } && inbox.Items.FirstOrDefault(i => i.Prompt is not null)?.Prompt is { } prompt)
            {
                chat.BeginTurn(turn + 1, prompt);
                // Only when the API has this does the agent get the prompt. So it never runs twice.
                if ((await sender.FlushAsync(ct)).Contains(prompt.Id))
                {
                    chat.ForgetTurn();
                    continue;
                }
                turn++;
                running = new Turn();
                running.Done = RunTurnAsync(running, prompt, chat, agent, ct);
                // After it is done, not as a part of it: looking too early would find a turn that still runs.
                _ = running.Done.ContinueWith(_ => Look(), ct);
            }

            await _look.WaitAsync(LookAnyway, ct);
        }
    }

    private async Task RunTurnAsync(Turn turn, Prompt prompt, Chat chat, AgentSession agent, CancellationToken ct)
    {
        try
        {
            var reason = await agent.PromptAsync(prompt, ct);
            var (end, detail) = reason switch
            {
                "end_turn" => (TurnEnd.Done, null),
                "cancelled" => (TurnEnd.Cancelled, null),
                _ => (TurnEnd.Failed, reason)
            };
            chat.EndTurn(end, detail);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The runner ends, and closes the turn itself.
        }
        catch (Exception) when (turn.IsStopping)
        {
            chat.EndTurn(TurnEnd.Cancelled);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "The turn failed");
            chat.EndTurn(TurnFailure.ReasonOf(ex), TurnFailure.TextOf(ex));
        }
    }

    private async Task StopTurnAsync(Turn turn, AgentSession agent, CancellationToken ct)
    {
        turn.IsStopping = true;
        try
        {
            await agent.CancelAsync(ct);
            await turn.Done.WaitAsync(StopPatience, time, ct);
        }
        catch (Exception ex) when (ex is TimeoutException or IOException)
        {
            _logger.LogWarning("The agent doesn't stop, it is started again");
            await agent.StopAsync();
        }
        catch (OperationCanceledException)
        {
            // The runner ends.
        }
    }

    private sealed class Turn
    {
        public Task Done { get; set; } = Task.CompletedTask;
        public volatile bool IsStopping;
    }
}
