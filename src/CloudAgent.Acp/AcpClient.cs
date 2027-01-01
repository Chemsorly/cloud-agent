using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CloudAgent.Acp;

/// <summary>What the tool said about itself in <c>initialize</c>.</summary>
/// <param name="Raw">The whole answer; tools announce more than the fields read here.</param>
public sealed record AcpAgentInfo(
    string? Name, string? Version, bool CanLoadSession, bool AcceptsImages, IReadOnlyList<string> AuthMethods, JsonElement Raw);

/// <summary>One <c>session/update</c>. <paramref name="Kind"/> is its <c>sessionUpdate</c>, for example <c>tool_call</c>.</summary>
public sealed record AcpUpdate(string SessionId, string Kind, JsonElement Content);

/// <summary>Decides for the person in front of the chat. Both calls may take as long as that person needs.</summary>
public interface IAcpUser
{
    /// <summary>Returns the <c>optionId</c> to answer with, or null to cancel. Gets the whole request.</summary>
    Task<string?> ChoosePermissionAsync(JsonElement request, CancellationToken ct);

    /// <summary>Returns the filled form, or null to dismiss the question. Gets the whole request.</summary>
    Task<JsonObject?> AnswerQuestionAsync(JsonElement request, CancellationToken ct);
}

/// <summary>The client side of ACP version 1, for one tool process.</summary>
public sealed class AcpClient : IAsyncDisposable
{
    public const int ProtocolVersion = 1;

    private readonly AcpProcess? _process;
    private readonly AcpConnection _connection;
    private readonly IAcpUser _user;
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _turns = new();

    public AcpClient(Stream fromAgent, Stream toAgent, IAcpUser user, IAcpTrace? trace = null)
    {
        _user = user;
        _connection = new AcpConnection(fromAgent, toAgent, OnRequestAsync, OnNotification, trace);
    }

    private AcpClient(AcpProcess process, IAcpUser user, IAcpTrace? trace)
        : this(process.FromAgent, process.ToAgent, user, trace) => _process = process;

    public static AcpClient Start(AcpLaunch launch, IAcpUser user, IAcpTrace? trace = null, Action<string>? onLog = null) =>
        new(AcpProcess.Start(launch, onLog), user, trace);

    /// <summary>Raised for every update, in order. All updates of a turn come before its prompt completes.</summary>
    public event Action<AcpUpdate>? Updated;

    /// <summary>Raised for notifications that are not session updates, such as a tool's own extensions.</summary>
    public event Action<string, JsonElement>? OtherNotification;

    /// <summary>Ends when the tool closes its side.</summary>
    public Task Completion => _connection.Completion;

    public async Task<AcpAgentInfo> InitializeAsync(string clientName, string clientVersion, CancellationToken ct = default)
    {
        var raw = await _connection.RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = ProtocolVersion,
            // Without this, tools switch questions off. Files and terminals stay with the tool: it runs in our container.
            ["clientCapabilities"] = new JsonObject { ["elicitation"] = new JsonObject { ["form"] = new JsonObject() } },
            ["clientInfo"] = new JsonObject { ["name"] = clientName, ["version"] = clientVersion }
        }, ct);

        var version = raw.TryGetProperty("protocolVersion", out var v) && v.TryGetInt32(out var number) ? number : 0;
        if (version != ProtocolVersion)
            throw new NotSupportedException($"The tool speaks ACP version {version}, not {ProtocolVersion}.");

        var info = Find(raw, "agentInfo");
        var capabilities = Find(raw, "agentCapabilities");
        var auth = Find(raw, "authMethods");
        return new AcpAgentInfo(
            Text(info, "name"),
            Text(info, "version"),
            Find(capabilities, "loadSession") is { ValueKind: JsonValueKind.True },
            Find(Find(capabilities, "promptCapabilities"), "image") is { ValueKind: JsonValueKind.True },
            auth is { ValueKind: JsonValueKind.Array } methods
                ? [.. methods.EnumerateArray().Select(m => Text(m, "id") ?? "?")]
                : [],
            raw);
    }

    /// <param name="meta">What only this tool understands.</param>
    /// <returns>The session's id, and the whole answer with its modes and options.</returns>
    public async Task<(string SessionId, JsonElement Raw)> NewSessionAsync(
        string directory, JsonArray? servers = null, JsonObject? meta = null, CancellationToken ct = default)
    {
        var raw = await _connection.RequestAsync("session/new", Setup(directory, servers, meta), ct);
        return (Text(raw, "sessionId") ?? throw new InvalidDataException("The tool returned no session id."), raw);
    }

    /// <summary>
    /// Continues a stored session. Its history arrives as updates before this completes.
    /// <paramref name="directory"/> must be the one the session was created in.
    /// </summary>
    /// <param name="meta">What only this tool understands.</param>
    public Task<JsonElement> LoadSessionAsync(
        string sessionId, string directory, JsonArray? servers = null, JsonObject? meta = null, CancellationToken ct = default)
    {
        var setup = Setup(directory, servers, meta);
        setup["sessionId"] = sessionId;
        return _connection.RequestAsync("session/load", setup, ct);
    }

    private static JsonObject Setup(string directory, JsonArray? servers, JsonObject? meta)
    {
        var setup = new JsonObject { ["cwd"] = directory, ["mcpServers"] = servers?.DeepClone() ?? new JsonArray() };
        if (meta is not null)
            setup["_meta"] = meta.DeepClone();
        return setup;
    }

    /// <summary>Sets one of the session's options, for example its model. The ids come from the answer to a new session.</summary>
    public Task<JsonElement> SetOptionAsync(string sessionId, string optionId, string value, CancellationToken ct = default) =>
        _connection.RequestAsync("session/set_config_option", new JsonObject
        {
            ["sessionId"] = sessionId, ["configId"] = optionId, ["value"] = value
        }, ct);

    /// <summary>Sends a request this class has no method for, such as <c>quota/status</c>.</summary>
    public Task<JsonElement> RequestAsync(string method, JsonObject parameters, CancellationToken ct = default) =>
        _connection.RequestAsync(method, parameters, ct);

    /// <summary>Runs one turn and returns its stop reason, for example <c>end_turn</c> or <c>cancelled</c>.</summary>
    /// <param name="content">ACP content blocks, see <see cref="AcpContent"/>.</param>
    public async Task<string> PromptAsync(string sessionId, IEnumerable<JsonObject> content, CancellationToken ct = default)
    {
        using var turn = new CancellationTokenSource();
        if (!_turns.TryAdd(sessionId, turn))
            throw new InvalidOperationException("The session already runs a turn.");
        try
        {
            var raw = await _connection.RequestAsync("session/prompt", new JsonObject
            {
                ["sessionId"] = sessionId, ["prompt"] = new JsonArray([.. content])
            }, ct);
            return Text(raw, "stopReason") ?? "unknown";
        }
        finally
        {
            _turns.TryRemove(sessionId, out _);
        }
    }

    /// <summary>
    /// Stops the running turn. Its <see cref="PromptAsync"/> then returns <c>cancelled</c>; open questions and permission
    /// requests of the turn are answered as cancelled, as ACP requires.
    /// </summary>
    public async Task CancelAsync(string sessionId, CancellationToken ct = default)
    {
        await _connection.NotifyAsync("session/cancel", new JsonObject { ["sessionId"] = sessionId }, ct);
        if (_turns.TryGetValue(sessionId, out var turn))
        {
            try
            {
                await turn.CancelAsync();
            }
            catch (ObjectDisposedException)
            {
                // The turn ended in the meantime.
            }
        }
    }

    private void OnNotification(string method, JsonElement parameters)
    {
        if (method == "session/update" && Find(parameters, "update") is { } update)
            Updated?.Invoke(new AcpUpdate(Text(parameters, "sessionId") ?? "", Text(update, "sessionUpdate") ?? "", update));
        else
            OtherNotification?.Invoke(method, parameters);
    }

    private async Task<JsonNode?> OnRequestAsync(string method, JsonElement parameters, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct, TurnToken(parameters));
        switch (method)
        {
            case "session/request_permission":
                var option = await OrNullWhenCancelledAsync(_user.ChoosePermissionAsync(parameters, cts.Token));
                return new JsonObject
                {
                    ["outcome"] = option is null
                        ? new JsonObject { ["outcome"] = "cancelled" }
                        : new JsonObject { ["outcome"] = "selected", ["optionId"] = option }
                };

            case "elicitation/create" when Text(parameters, "mode") == "form":
                var form = await OrNullWhenCancelledAsync(_user.AnswerQuestionAsync(parameters, cts.Token));
                return form is null
                    ? new JsonObject { ["action"] = "cancel" }
                    : new JsonObject { ["action"] = "accept", ["content"] = form };

            default:
                throw new AcpErrorException(AcpErrorCodes.MethodNotFound, $"Method not found: {method}");
        }
    }

    private CancellationToken TurnToken(JsonElement parameters)
    {
        try
        {
            return Text(parameters, "sessionId") is { } id && _turns.TryGetValue(id, out var turn) ? turn.Token : default;
        }
        catch (ObjectDisposedException)
        {
            return new CancellationToken(canceled: true); // The turn has just ended.
        }
    }

    private static async Task<T?> OrNullWhenCancelledAsync<T>(Task<T?> answer) where T : class
    {
        try
        {
            return await answer;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    private static JsonElement? Find(JsonElement? parent, string name) =>
        parent is { ValueKind: JsonValueKind.Object } p && p.TryGetProperty(name, out var value) ? value : null;

    private static string? Text(JsonElement? parent, string name) =>
        Find(parent, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    public async ValueTask DisposeAsync()
    {
        if (_process is not null)
            await _process.DisposeAsync();
        await _connection.DisposeAsync();
    }
}

/// <summary>Builds ACP content blocks for a prompt.</summary>
public static class AcpContent
{
    public static JsonObject Text(string text) => new() { ["type"] = "text", ["text"] = text };

    /// <summary>A file the agent can open by itself.</summary>
    public static JsonObject Link(string uri, string name, string mimeType, long size) =>
        new() { ["type"] = "resource_link", ["uri"] = uri, ["name"] = name, ["mimeType"] = mimeType, ["size"] = size };

    public static JsonObject Image(byte[] data, string mimeType) =>
        new() { ["type"] = "image", ["data"] = Convert.ToBase64String(data), ["mimeType"] = mimeType };
}
