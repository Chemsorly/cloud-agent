using CloudAgent.Contracts;

namespace CloudAgent.Web;

/// <summary>Follows the list of all sessions.</summary>
public sealed class SessionListFeed(Api api, Wakeups wakeups) : Feed(wakeups)
{
    private Dictionary<Guid, SessionInfo> _sessions = [];

    /// <summary>Null until the first answer.</summary>
    public IReadOnlyList<SessionInfo>? Sessions { get; private set; }

    /// <summary>Agents and limits. Null until the first answer.</summary>
    public Offer? Offer { get; private set; }

    protected override async Task FollowAsync(CancellationToken ct)
    {
        // Every connection begins with all sessions.
        var isFirst = true;
        await foreach (var part in api.FollowListAsync(ct))
        {
            if (isFirst)
                _sessions = [];
            isFirst = false;
            foreach (var session in part.Changed)
                _sessions[session.Id] = session;
            foreach (var session in part.Gone ?? [])
                _sessions.Remove(session);
            Offer = part.Offer ?? Offer;
            Sessions = [.. _sessions.Values.OrderByDescending(s => s.LastActivity)];
            Received();
        }
    }
}
