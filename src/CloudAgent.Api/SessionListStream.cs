using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using CloudAgent.Contracts;

namespace CloudAgent.Api;

/// <summary>Follows all sessions of one person for one browser.</summary>
internal sealed class SessionListStream(SessionStore sessions, SessionNews news, IHostApplicationLifetime lifetime)
{
    private static readonly TimeSpan SignOfLife = TimeSpan.FromSeconds(15);

    /// <summary>A working session changes several times per second. The list doesn't need all of that.</summary>
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(1);

    public async IAsyncEnumerable<SseItem<string>> FollowAsync(Owner owner, [EnumeratorCancellation] CancellationToken ct)
    {
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.ApplicationStopping);
        using var subscription = news.Subscribe(null);
        var known = new Known();
        var isFirst = true;
        while (true)
        {
            SessionListPart part;
            var changed = false;
            try
            {
                part = known.Change(await sessions.ListAsync(owner, ending.Token), await sessions.OfferAsync(owner, ending.Token));
            }
            catch (OperationCanceledException)
            {
                yield break;
            }
            if (isFirst || part is not { Changed: [], Gone: null, Offer: null })
                yield return new SseItem<string>(Sql.ToJson(part));
            isFirst = false;

            try
            {
                await Task.Delay(Pause, ending.Token);
                changed = await subscription.WaitAsync(SignOfLife, ending.Token);
            }
            catch (OperationCanceledException)
            {
                yield break;
            }
            if (!changed)
                yield return new SseItem<string>(Sql.ToJson(new SessionListPart([])));
        }
    }

    /// <summary>What the browser has already.</summary>
    private sealed class Known
    {
        private readonly Dictionary<Guid, string> _sessions = [];
        private string? _offer;

        /// <returns>Only what is different from last time.</returns>
        public SessionListPart Change(IEnumerable<SessionInfo> sessions, Offer offer)
        {
            // What waits is part of the chat, not of the list.
            var now = sessions.Select(s => s with { Waiting = null }).ToList();
            var changes = now.Where(s => _sessions.GetValueOrDefault(s.Id) != Sql.ToJson(s)).ToList();
            var gone = _sessions.Keys.Except(now.Select(s => s.Id)).ToList();
            foreach (var session in changes)
                _sessions[session.Id] = Sql.ToJson(session);
            foreach (var session in gone)
                _sessions.Remove(session);
            var before = _offer;
            _offer = Sql.ToJson(offer);
            return new SessionListPart(changes, gone.Count > 0 ? gone : null, _offer == before ? null : offer);
        }
    }
}
