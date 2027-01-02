using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CloudAgent.Acp;

/// <summary>Answers a request of the other side with its <c>result</c>, or throws <see cref="AcpErrorException"/>.</summary>
public delegate Task<JsonNode?> AcpRequestHandler(string method, JsonElement parameters, CancellationToken ct);

/// <summary>Handles a notification. Called one at a time, in the order of arrival.</summary>
public delegate void AcpNotificationHandler(string method, JsonElement parameters);

/// <summary>
/// JSON-RPC 2.0 as ACP uses it on stdio: one message per line, requests in both directions. Knows nothing about sessions
/// or methods.
/// </summary>
/// <remarks>
/// Notifications are handled on the read loop, so all updates of a turn are handled before the answer to its prompt
/// completes. Requests of the agent run beside the loop: a question may stay open for hours while updates go on.
/// </remarks>
public sealed class AcpConnection : IAsyncDisposable
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonElement EmptyObject = JsonDocument.Parse("{}").RootElement;

    private readonly StreamReader _reader;
    private readonly StreamWriter _writer;
    private readonly IAcpTrace? _trace;
    private readonly AcpRequestHandler _onRequest;
    private readonly AcpNotificationHandler _onNotification;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonElement>> _pending = new();
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _incoming = new();
    private readonly CancellationTokenSource _closed = new();
    private long _lastId;

    /// <param name="fromAgent">What the agent writes (its stdout).</param>
    /// <param name="toAgent">What the agent reads (its stdin).</param>
    public AcpConnection(
        Stream fromAgent, Stream toAgent, AcpRequestHandler onRequest, AcpNotificationHandler onNotification,
        IAcpTrace? trace = null)
    {
        _reader = new StreamReader(fromAgent, Utf8);
        _writer = new StreamWriter(toAgent, Utf8) { NewLine = "\n" };
        _onRequest = onRequest;
        _onNotification = onNotification;
        _trace = trace;
        Completion = Task.Run(ReadLoopAsync, CancellationToken.None);
    }

    /// <summary>Ends when the agent closes its side. Never faults.</summary>
    public Task Completion { get; }

    /// <summary>
    /// Sends a request and waits for its result. Cancelling <paramref name="ct"/> sends <c>$/cancel_request</c> and stops
    /// waiting; a late answer is ignored.
    /// </summary>
    public async Task<JsonElement> RequestAsync(string method, JsonNode? parameters, CancellationToken ct = default)
    {
        var id = Interlocked.Increment(ref _lastId);
        var answer = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = answer;
        try
        {
            // Checked after registering: the loop fails what is registered when it ends, and nothing later.
            if (_closed.IsCancellationRequested)
                throw Closed();

            await SendAsync(new JsonObject
            {
                ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters ?? new JsonObject()
            }, ct);
            return await answer.Task.WaitAsync(ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            await TryNotifyAsync("$/cancel_request", new JsonObject { ["requestId"] = id });
            throw;
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    public Task NotifyAsync(string method, JsonNode? parameters, CancellationToken ct = default) =>
        SendAsync(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method, ["params"] = parameters ?? new JsonObject() }, ct);

    private async Task TryNotifyAsync(string method, JsonNode parameters)
    {
        try
        {
            await NotifyAsync(method, parameters, CancellationToken.None);
        }
        catch (AcpClosedException)
        {
            // Nobody is left to tell.
        }
    }

    private async Task SendAsync(JsonObject message, CancellationToken ct)
    {
        // JSON escapes line breaks inside strings, so a message is always one line.
        var line = message.ToJsonString();
        await _writeLock.WaitAsync(ct);
        try
        {
            _trace?.Record(AcpDirection.ClientToAgent, line);
            // Not cancellable: half a line would break every later message.
            await _writer.WriteLineAsync(line.AsMemory(), CancellationToken.None);
            await _writer.FlushAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            throw Closed(ex);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadLoopAsync()
    {
        Exception? cause = null;
        try
        {
            while (await _reader.ReadLineAsync() is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                    continue;
                _trace?.Record(AcpDirection.AgentToClient, line);
                Dispatch(line);
            }
        }
        catch (Exception ex)
        {
            // The agent is gone, or a notification handler failed. Either way nobody may be left waiting.
            cause = ex;
        }

        await _closed.CancelAsync();
        foreach (var answer in _pending.Values)
            answer.TrySetException(Closed(cause));
    }

    private void Dispatch(string line)
    {
        JsonElement message;
        try
        {
            using var document = JsonDocument.Parse(BrokenText.Repair(line));
            message = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return; // Not allowed on stdout, but tools do print there. The trace has it.
        }

        if (message.ValueKind != JsonValueKind.Object)
            return;

        var hasId = message.TryGetProperty("id", out var id) && id.ValueKind != JsonValueKind.Null;
        if (!message.TryGetProperty("method", out var methodProperty) || methodProperty.GetString() is not { } method)
        {
            if (hasId)
                CompleteAnswer(id, message);
            return;
        }

        var parameters = message.TryGetProperty("params", out var p) ? p : EmptyObject;
        if (hasId)
        {
            var cts = CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
            _incoming[id.GetRawText()] = cts;
            // Starts in any case, because it also cleans up.
            _ = Task.Run(() => AnswerAsync(id, method, parameters, cts), CancellationToken.None);
        }
        else if (method == "$/cancel_request")
        {
            if (parameters.TryGetProperty("requestId", out var cancelled)
                && _incoming.TryGetValue(cancelled.GetRawText(), out var cts))
                _ = cts.CancelAsync();
        }
        else
        {
            _onNotification(method, parameters);
        }
    }

    private void CompleteAnswer(JsonElement id, JsonElement message)
    {
        if (NumberOf(id) is not { } key || !_pending.TryGetValue(key, out var answer))
            return;

        if (message.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
        {
            var code = error.TryGetProperty("code", out var c) && c.TryGetInt32(out var value) ? value : AcpErrorCodes.InternalError;
            var text = error.TryGetProperty("message", out var m) ? m.GetString() : null;
            JsonElement? data = error.TryGetProperty("data", out var d) ? d : null;
            answer.TrySetException(new AcpErrorException(code, text ?? "Unknown error", data));
        }
        else
        {
            answer.TrySetResult(message.TryGetProperty("result", out var result) ? result : EmptyObject);
        }
    }

    /// <summary>Our ids are numbers; some agents send them back as text.</summary>
    private static long? NumberOf(JsonElement id) => id.ValueKind switch
    {
        JsonValueKind.Number => id.TryGetInt64(out var number) ? number : null,
        JsonValueKind.String => long.TryParse(id.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null,
        _ => null
    };

    private async Task AnswerAsync(JsonElement id, string method, JsonElement parameters, CancellationTokenSource cts)
    {
        var response = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = JsonNode.Parse(id.GetRawText()) };
        try
        {
            response["result"] = await _onRequest(method, parameters, cts.Token);
        }
        catch (AcpErrorException ex)
        {
            response["error"] = Error(ex.Code, ex.Message);
        }
        catch (OperationCanceledException)
        {
            response["error"] = Error(AcpErrorCodes.RequestCancelled, "Request cancelled");
        }
        catch (Exception ex)
        {
            // A failing handler must not leave the agent waiting forever.
            response["error"] = Error(AcpErrorCodes.InternalError, ex.Message);
        }
        finally
        {
            _incoming.TryRemove(id.GetRawText(), out _);
            cts.Dispose();
        }

        try
        {
            // Also when the request was cancelled: the agent waits for an answer.
            await SendAsync(response, CancellationToken.None);
        }
        catch (AcpClosedException)
        {
            // The agent went away before it got the answer.
        }
    }

    private static JsonObject Error(int code, string message) => new() { ["code"] = code, ["message"] = message };

    private static AcpClosedException Closed(Exception? inner = null) => new("The agent closed the connection.", inner);

    /// <summary>Closes the agent's stdin, which tells it to exit, and waits until it has closed its side.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            await _writer.DisposeAsync();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // Already closed by the other side.
        }
        await Completion;
        _reader.Dispose();
        _closed.Dispose();
    }
}
