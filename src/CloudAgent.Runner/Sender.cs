using CloudAgent.Contracts;

namespace CloudAgent.Runner;

/// <summary>
/// Brings the chat to the API, one batch after the other. A batch is repeated until the API has it; the agent works on in the
/// meantime.
/// </summary>
internal sealed class Sender(ApiClient api, Chat chat, Pictures pictures, Guid startId, IReadOnlyList<string> secrets)
{
    private const int MostEvents = 200;
    private const string Mask = "[hidden]";
    private static readonly TimeSpan Pace = TimeSpan.FromMilliseconds(200);

    private readonly SemaphoreSlim _news = new(0, 1);
    private readonly SemaphoreSlim _hurry = new(0, 1);
    private readonly Lock _lock = new();
    private readonly List<long> _handled = [];
    private readonly HashSet<Guid> _refused = [];
    private readonly List<TaskCompletionSource> _waiting = [];
    // As they look inside of JSON.
    private readonly string[] _secrets = [.. secrets.Select(s => ApiClient.Json(s)[1..^1])];

    /// <summary>Tells the API with the next batch that an inbox item is done.</summary>
    public void MarkHandled(long item)
    {
        lock (_lock)
            _handled.Add(item);
        Signal(_news);
    }

    /// <summary>Completes when everything up to now is stored.</summary>
    /// <returns>The prompts the API has refused.</returns>
    public async Task<IReadOnlySet<Guid>> FlushAsync(CancellationToken ct)
    {
        var stored = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
            _waiting.Add(stored);
        Signal(_hurry);
        Signal(_news);
        await stored.Task.WaitAsync(ct);
        lock (_lock)
            return _refused.ToHashSet();
    }

    public async Task RunAsync(CancellationToken ct)
    {
        chat.Changed += () => Signal(_news);
        var number = 0L;
        while (true)
        {
            await _news.WaitAsync(chat.HasLooseText ? Pace : Timeout.InfiniteTimeSpan, ct);
            await _hurry.WaitAsync(Pace, ct);

            bool more;
            do
                more = await SendBatchAsync(++number, ct);
            while (more);
        }
    }

    /// <returns>True when there is more to send.</returns>
    private async Task<bool> SendBatchAsync(long number, CancellationToken ct)
    {
        long[] handled;
        TaskCompletionSource[] waiting;
        lock (_lock)
        {
            handled = [.. _handled];
            waiting = [.. _waiting];
            _handled.Clear();
            _waiting.Clear();
        }
        var (events, draft, contents) = chat.Take(MostEvents);
        var more = events.Count == MostEvents;
        var sent = await pictures.ApplyAsync(events, contents, ct);

        var json = ApiClient.Json(new RunnerBatch(startId, number, sent, draft, handled));
        foreach (var secret in _secrets)
            json = json.Replace(secret, Mask, StringComparison.Ordinal);
        var result = await api.SendBatchAsync(json, ct);

        lock (_lock)
        {
            _refused.UnionWith(result.Refused ?? []);
            if (more)
                _waiting.AddRange(waiting);
        }
        if (!more)
            foreach (var stored in waiting)
                stored.SetResult();
        return more;
    }

    private static void Signal(SemaphoreSlim semaphore)
    {
        try
        {
            semaphore.Release();
        }
        catch (SemaphoreFullException)
        {
            // Signalled already, once is enough.
        }
    }
}
