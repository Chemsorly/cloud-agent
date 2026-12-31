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
        var known = new Dictionary<Guid, string>();
        string? knownOffer = null;
        for (var isFirst = true; ; isFirst = false)
        {
            SessionListPart part;
            var changed = false;
            try
            {
                // What waits is part of the chat, not of the list.
                var now = (await sessions.ListAsync(owner, ending.Token)).Select(s => s with { Waiting = null }).ToList();
                var changes = now.Where(s => known.GetValueOrDefault(s.Id) != Sql.ToJson(s)).ToList();
                var gone = known.Keys.Except(now.Select(s => s.Id)).ToList();
                foreach (var session in changes)
                    known[session.Id] = Sql.ToJson(session);
                foreach (var session in gone)
                    known.Remove(session);
                var offer = await sessions.OfferAsync(owner, ending.Token);
                part = new SessionListPart(changes, gone.Count > 0 ? gone : null,
                    Sql.ToJson(offer) == knownOffer ? null : offer);
                knownOffer = Sql.ToJson(offer);
            }
            catch (OperationCanceledException)
            {
                yield break;
            }
            if (isFirst || part is not { Changed: [], Gone: null, Offer: null })
                yield return new SseItem<string>(Sql.ToJson(part));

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
}
