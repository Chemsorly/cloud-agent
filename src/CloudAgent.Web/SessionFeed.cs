using CloudAgent.Chat;
using CloudAgent.Contracts;

namespace CloudAgent.Web;

/// <summary>Follows one session.</summary>
public sealed class SessionFeed(Api api, Wakeups wakeups, Guid session) : Feed(wakeups)
{
    public Guid Id => session;
    public ChatLog Log { get; } = new();
    public SessionInfo? Session { get; private set; }

    protected override async Task FollowAsync(CancellationToken ct)
    {
        await foreach (var part in api.FollowAsync(session, Log.LastSeq, ct))
        {
            Log.Add(part.Events, part.Draft);
            Session = part.Session ?? Session;
            Received();
        }
    }

    /// <summary>The whole conversation, also what was never on the screen.</summary>
    public async Task<IReadOnlyList<ChatTurn>> ReadAllAsync()
    {
        var log = new ChatLog();
        log.Add((await api.ReadBeforeAsync(session, Log.LastSeq + 1)).Events, null);
        while (log.HasOlder)
            log.AddOlder((await api.ReadBeforeAsync(session, log.FirstSeq)).Events);
        return new ChatTurns().From(log.Items);
    }

    /// <summary>A failure doesn't matter: scrolling tries again.</summary>
    public async Task LoadOlderAsync()
    {
        try
        {
            Log.AddOlder((await api.ReadBeforeAsync(session, Log.FirstSeq)).Events);
        }
        catch (HttpRequestException)
        {
            await Task.Delay(TimeSpan.FromSeconds(1));
        }
    }
}
