using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using CloudAgent.Acp;
using CloudAgent.Contracts;
using CloudAgent.Runner.Agents;

namespace CloudAgent.Runner;

/// <summary>The agent with its one session. It is started when it is needed, and again after it has crashed.</summary>
internal sealed class AgentSession(
    RunnerSettings settings, AgentMapping mapping, UserSettings user, Attachments attachments, Chat chat, IAcpTrace trace, IReadOnlyList<Variable> login, ILogger<AgentSession> logger) : IAcpUser, IAsyncDisposable
{
    private readonly SemaphoreSlim _starting = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<IReadOnlyList<FieldAnswer>?>> _questions = new();
    private readonly string _idFile = Path.Combine(settings.Own, "session");
    private AcpClient? _client;
    private JsonElement _options;
    private string _id = "";
    private ModelChoice? _model;

    /// <summary>Counts from the next prompt on.</summary>
    public void ChooseModel(ModelChoice? model) => _model = model;

    /// <summary>Starts the agent if it isn't running, and creates or loads the session.</summary>
    public async Task<AcpClient> StartAsync(CancellationToken ct)
    {
        await _starting.WaitAsync(ct);
        try
        {
            if (_client is { Completion.IsCompleted: false } running)
                return running;
            await StopAsync();

            var command = settings.Agent.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var client = AcpClient.Start(
                new AcpLaunch(command[0], command[1..], settings.Workspace, Variables()),
                this, trace, line => logger.LogDebug("Agent: {Line}", line));
            try
            {
                client.Updated += chat.Handle;
                client.OtherNotification += chat.Handle;
                await client.InitializeAsync("cloud-agent", "1", ct);
                await OpenSessionAsync(client, ct);
            }
            catch
            {
                await client.DisposeAsync();
                throw;
            }
            return _client = client;
        }
        finally
        {
            _starting.Release();
        }
    }

    /// <summary>Runs one turn and returns ACP's reason for its end.</summary>
    public async Task<string> PromptAsync(Prompt prompt, CancellationToken ct)
    {
        var client = await StartAsync(ct);
        if (_model is { } model)
        {
            await SetOptionAsync(client, "model", model.Model, ct);
            await SetOptionAsync(client, "thought_level", model.Effort, ct);
            _model = null;
        }
        var files = await attachments.SaveAsync(prompt.Files ?? [], ct);
        // Models refuse an empty text.
        return await client.PromptAsync(_id, string.IsNullOrWhiteSpace(prompt.Text) ? [.. files] : [AcpContent.Text(prompt.Text), .. files], ct);
    }

    public async Task CancelAsync(CancellationToken ct)
    {
        if (_client is { Completion.IsCompleted: false } client)
            await client.CancelAsync(_id, ct);
    }

    /// <summary>Ends the agent and everything it has started.</summary>
    public async Task StopAsync()
    {
        if (Interlocked.Exchange(ref _client, null) is { } client)
            await client.DisposeAsync();
    }

    /// <returns>False when the question isn't open here.</returns>
    public bool Answer(Answer answer) =>
        _questions.TryRemove(answer.AskingId, out var question) && question.TrySetResult(answer.Fields);

    public async Task<string?> ChoosePermissionAsync(JsonElement request, CancellationToken ct) =>
        Questions.ToOption(await AskAsync(id => Questions.ToPermission(id, request.ToNode()), ct));

    public async Task<JsonObject?> AnswerQuestionAsync(JsonElement request, CancellationToken ct)
    {
        var node = request.ToNode();
        return Questions.ToForm(await AskAsync(id => Questions.ToQuestion(id, mapping.QuestionText(node), node), ct), node);
    }

    public async ValueTask DisposeAsync() => await StopAsync();

    /// <summary>The later one of two with the same name counts.</summary>
    private Dictionary<string, string?> Variables() => login.Concat(user.Variables).Append(new Variable("HOME", settings.Home))
        .GroupBy(v => v.Name).ToDictionary(v => v.Key, v => v.Last().Value);

    /// <summary>In the form of ACP.</summary>
    private JsonArray Servers()
    {
        static JsonArray ValuesOf(McpServer server) =>
            [.. (server.Values ?? []).Select(v => new JsonObject { ["name"] = v.Name, ["value"] = v.Value })];

        return [.. user.Servers.Select(server =>
        {
            if (server.Transport != McpTransport.Stdio)
                return new JsonObject
                {
                    ["type"] = server.Transport == McpTransport.Sse ? "sse" : "http", ["name"] = server.Name, ["url"] = server.Target,
                    ["headers"] = ValuesOf(server)
                };
            var command = CommandLine.Split(server.Target);
            return new JsonObject
            {
                ["name"] = server.Name, ["command"] = command[0], ["args"] = new JsonArray([.. command.Skip(1).Select(a => (JsonNode)a)]),
                ["env"] = ValuesOf(server)
            };
        })];
    }

    /// <summary>What the agent should know about its servers stands where the descriptions of its tools are.</summary>
    private JsonObject? Meta()
    {
        var texts = user.Servers.Where(s => !string.IsNullOrWhiteSpace(s.Instructions))
            .Select(s => $"# MCP server `{s.Name}`\n\n{s.Instructions!.Trim()}").ToList();
        return texts is [] ? null : mapping.AddToSystemPrompt(string.Join("\n\n", texts));
    }

    private async Task<IReadOnlyList<FieldAnswer>?> AskAsync(Func<string, Asking> toAsking, CancellationToken ct)
    {
        var id = $"{Guid.NewGuid():N}";
        var question = _questions[id] = new TaskCompletionSource<IReadOnlyList<FieldAnswer>?>(TaskCreationOptions.RunContinuationsAsynchronously);
        chat.Ask(toAsking(id));
        try
        {
            return await question.Task.WaitAsync(ct);
        }
        finally
        {
            _questions.TryRemove(id, out _);
        }
    }

    private async Task OpenSessionAsync(AcpClient client, CancellationToken ct)
    {
        if (File.Exists(_idFile))
        {
            _id = await File.ReadAllTextAsync(_idFile, ct);
            chat.Mute(true);
            try
            {
                _options = await client.LoadSessionAsync(_id, settings.Workspace, Servers(), Meta(), ct);
            }
            finally
            {
                chat.Mute(false);
            }
        }
        else
        {
            (_id, _options) = await client.NewSessionAsync(settings.Workspace, Servers(), Meta(), ct);
            await File.WriteAllTextAsync(_idFile, _id, ct);
        }
        // A model that waits to be set is the truth, not the one the agent begins with.
        if (_model is null)
            chat.HandleOptions(_options);
    }

    private async Task SetOptionAsync(AcpClient client, string category, string? value, CancellationToken ct)
    {
        var option = _options.ToNode().Items("configOptions").FirstOrDefault(o => o.Text("category") == category);
        if (value is null || option.Text("id") is not { } id || option.Text("currentValue") == value)
            return;
        // The answer has all options again: another model can have other levels of effort.
        _options = await client.SetOptionAsync(_id, id, value, ct);
        chat.HandleOptions(_options);
    }
}
