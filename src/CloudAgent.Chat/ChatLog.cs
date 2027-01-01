using CloudAgent.Contracts;

namespace CloudAgent.Chat;

/// <summary>Something to show. The log replaces an item with the same <paramref name="Key"/> when there is news about it.</summary>
/// <param name="Seq">Of the newest entry about it. 0 as long as it is only a draft.</param>
/// <param name="Since">When it first appeared. For a running step, that is when it began.</param>
/// <param name="Until">When the newest entry about it was made.</param>
/// <param name="IsDraft">Still being written.</param>
public sealed record ChatItem(
    string Key, int? Turn, EventData Data, long Seq, DateTimeOffset Since, DateTimeOffset Until, bool IsDraft);

/// <summary>What a chat shows: the entries of the log, and after them what is in progress.</summary>
public sealed class ChatLog
{
    private readonly List<SessionEvent> _events = [];
    private readonly List<ChatItem> _log = [];
    private readonly Dictionary<string, int> _places = [];
    private IReadOnlyList<Entry> _draft = [];
    private Dictionary<string, ChatItem> _drafted = [];

    /// <summary>Of the newest entry. The next request asks for everything after it.</summary>
    public long LastSeq => _events is [.., var last] ? last.Seq : 0;

    /// <summary>Of the oldest entry. Before it may be more.</summary>
    public long FirstSeq => _events is [var first, ..] ? first.Seq : 0;

    public bool HasOlder => FirstSeq > 1;

    /// <summary>Oldest first.</summary>
    public IReadOnlyList<ChatItem> Items { get; private set; } = [];

    /// <summary>The newest state of what is not part of the conversation.</summary>
    public Usage? Usage { get; private set; }

    /// <summary>The agent's current task list, outside of the turns.</summary>
    public Plan? Plan { get; private set; }

    /// <param name="draft">Null when it is the same as before.</param>
    public void Add(IEnumerable<SessionEvent> events, IReadOnlyList<Entry>? draft)
    {
        foreach (var entry in events)
            if (entry.Seq > LastSeq)
            {
                _events.Add(entry);
                Take(entry);
            }
        _draft = draft ?? _draft;
        Build();
    }

    /// <summary>What comes before the oldest entry.</summary>
    public void AddOlder(IReadOnlyList<SessionEvent> events)
    {
        var first = FirstSeq;
        _events.InsertRange(0, [.. events.Where(e => e.Seq < first)]);
        _log.Clear();
        _places.Clear();
        foreach (var entry in _events)
            Take(entry);
        Build();
    }

    private void Take(SessionEvent entry)
    {
        if (entry.Read() is not { } data)
            return; // From a newer version. After a reload the app knows it.
        if (data is Usage usage)
            Usage = usage;
        // NOTE [WARNING] src/CloudAgent.Chat/ChatLog.cs:70 — Plan is reconstructed only from events in the loaded page (the newest 300 on initial load). If the latest plan event is older than that window (for example a long turn with more than 300 tool updates after the plan was posted), Log.Plan stays null and the task list disappears on reload; the runner mutes history on session load and does not resend the current plan, so nothing restores it.
        if (data is Plan plan)
            Plan = plan;
        if (KeyOf(data, entry.Turn, entry.Seq) is not { } key)
            return;
        if (_places.TryGetValue(key, out var place))
            _log[place] = _log[place] with { Data = data, Seq = entry.Seq, Until = entry.Time };
        else
        {
            _places[key] = _log.Count;
            _log.Add(new ChatItem(key, entry.Turn, data, entry.Seq, entry.Time, entry.Time, false));
        }
    }

    private void Build()
    {
        var items = _log.ToList();
        var drafted = new Dictionary<string, ChatItem>();
        foreach (var entry in _draft)
        {
            if (entry.Read() is not { } data)
                continue;
            if (data is Usage usage)
                Usage = usage;
            if (data is Plan plan)
                Plan = plan;
            if (KeyOf(data, entry.Turn, 0) is not { } key)
                continue;
            var now = DateTimeOffset.UtcNow;
            // A running step has its place in the log already, and the draft only knows it better.
            var known = _places.TryGetValue(key, out var place);
            var item = known ? items[place] with { Data = data, IsDraft = true }
                : new ChatItem(key, entry.Turn, data, 0, _drafted.GetValueOrDefault(key)?.Since ?? now, now, true);
            // Nothing new about it: the same object, so nothing is drawn again.
            if (_drafted.TryGetValue(key, out var before) && before with { Until = item.Until } == item)
                item = before;
            drafted[key] = item;
            if (known)
                items[place] = item;
            else
                items.Add(item);
        }
        _drafted = drafted;
        Items = items;
    }

    /// <returns>Null for what isn't part of the conversation.</returns>
    private static string? KeyOf(EventData data, int? turn, long seq) => data switch
    {
        AgentText text => $"text {text.Id}",
        AgentThought thought => $"text {thought.Id}",
        ToolCall call => $"tool {call.Id}",
        Asking asking => $"asking {asking.Id}",
        TurnStarted started => $"prompt {started.Prompt.Id}",
        TurnEnded => $"end {turn}",
        OtherMessage => $"entry {seq}",
        _ => null
    };
}
