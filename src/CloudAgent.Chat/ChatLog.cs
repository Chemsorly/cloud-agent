using CloudAgent.Contracts;

namespace CloudAgent.Chat;

/// <summary>Something to show. The log replaces an item with the same <paramref name="Key"/> when there is news about it.</summary>
/// <param name="Since">When it first appeared. For a running step, that is when it began.</param>
/// <param name="IsDraft">Still being written.</param>
public sealed record ChatItem(string Key, int? Turn, EventData Data, DateTimeOffset Since, bool IsDraft);

/// <summary>What a chat shows: the entries of the log, and after them what is in progress.</summary>
public sealed class ChatLog
{
    private readonly List<ChatItem> _log = [];
    private readonly Dictionary<string, int> _places = [];

    /// <summary>Of the newest entry. The next request asks for everything after it.</summary>
    public long LastSeq { get; private set; }

    /// <summary>Oldest first.</summary>
    public IReadOnlyList<ChatItem> Items { get; private set; } = [];

    /// <summary>The newest state of what is not part of the conversation.</summary>
    public Usage? Usage { get; private set; }

    private IReadOnlyList<Entry> _draft = [];

    /// <param name="draft">Null when it is the same as before.</param>
    public void Add(IEnumerable<SessionEvent> events, IReadOnlyList<Entry>? draft)
    {
        foreach (var entry in events.Where(e => e.Seq > LastSeq))
        {
            LastSeq = entry.Seq;
            if (entry.Read() is not { } data)
                continue; // From a newer version. After a reload the app knows it.
            if (data is Usage usage)
                Usage = usage;
            if (KeyOf(data, entry.Turn) is not { } key)
                continue;
            if (_places.TryGetValue(key, out var place))
            {
                _log[place] = _log[place] with { Data = data };
                continue;
            }
            _places[key] = _log.Count;
            _log.Add(new ChatItem(key, entry.Turn, data, entry.Time, false));
        }

        _draft = draft ?? _draft;
        var items = _log.ToList();
        foreach (var entry in _draft)
        {
            if (entry.Read() is not { } data)
                continue;
            if (data is Usage usage)
                Usage = usage;
            if (KeyOf(data, entry.Turn) is not { } key)
                continue;
            // A running step has its place in the log already, and the draft only knows it better.
            if (_places.TryGetValue(key, out var place))
                items[place] = items[place] with { Data = data, IsDraft = true };
            else
                items.Add(new ChatItem(key, entry.Turn, data, DateTimeOffset.UtcNow, true));
        }
        Items = items;
    }

    /// <returns>Null for what isn't part of the conversation.</returns>
    private string? KeyOf(EventData data, int? turn) => data switch
    {
        AgentText text => $"text {text.Id}",
        AgentThought thought => $"text {thought.Id}",
        ToolCall call => $"tool {call.Id}",
        Asking asking => $"asking {asking.Id}",
        TurnStarted started => $"prompt {started.Prompt.Id}",
        TurnEnded => $"end {turn}",
        OtherMessage => $"entry {LastSeq}",
        _ => null
    };
}
