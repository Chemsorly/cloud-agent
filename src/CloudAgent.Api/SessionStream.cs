using System.Data;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using CloudAgent.Contracts;
using Npgsql;

namespace CloudAgent.Api;

/// <summary>Follows one session for one browser.</summary>
internal sealed class SessionStream(NpgsqlDataSource database, SessionNews news, SessionStore sessions, IHostApplicationLifetime lifetime)
{
    private const int MostEvents = 500;

    /// <summary>Proxies close connections that are silent, and the browser needs to know that the line is still there.</summary>
    private static readonly TimeSpan SignOfLife = TimeSpan.FromSeconds(15);

    /// <returns>Null when there is no such session.</returns>
    public async Task<IResult?> OpenAsync(Owner owner, Guid session, long after, CancellationToken ct) =>
        await LookAsync(owner, session, after, ct) is null
            ? null
            : TypedResults.ServerSentEvents(FollowAsync(owner, session, after, ct));

    private async IAsyncEnumerable<SseItem<string>> FollowAsync(
        Owner owner, Guid session, long after, [EnumeratorCancellation] CancellationToken ct)
    {
        // An open stream must not hold up the end of the API. The browser connects to another replica.
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.ApplicationStopping);
        using var subscription = news.Subscribe(session);
        string? draft = null, info = null;
        while (true)
        {
            Seen? seen;
            try
            {
                seen = await LookAsync(owner, session, after, ending.Token);
            }
            catch (OperationCanceledException)
            {
                yield break;
            }
            if (seen is null)
                yield break; // Deleted.

            var part = new StreamPart(seen.Events);
            if (seen.Events is [.., var last])
                after = last.Seq;
            var more = seen.Events.Count == MostEvents;
            if (!more)
            {
                // The draft belongs to the end of the log.
                var (newDraft, newInfo) = (Sql.ToJson(seen.Draft), Sql.ToJson(seen.Info));
                part = part with { Draft = newDraft == draft ? null : seen.Draft, Session = newInfo == info ? null : seen.Info };
                (draft, info) = (newDraft, newInfo);
            }
            if (part is not { Events: [], Draft: null, Session: null })
                yield return new SseItem<string>(Sql.ToJson(part));
            if (more)
                continue;

            var changed = false;
            try
            {
                changed = await subscription.WaitAsync(SignOfLife, ending.Token);
            }
            catch (OperationCanceledException)
            {
                yield break;
            }
            if (!changed)
                yield return new SseItem<string>(Sql.ToJson(new StreamPart([])));
        }
    }

    /// <summary>One moment of the session: log, draft and state belong together.</summary>
    private async Task<Seen?> LookAsync(Owner owner, Guid session, long after, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var moment = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        if (await sessions.ReadAsync(connection, "id = $1 and owner = $2", [session, owner.Id], ct) is not [var info])
            return null;
        var events = await connection.QueryAsync(
            "select seq, time, turn, type, data from events where session = $1 and seq > $2 order by seq limit $3",
            [session, after, MostEvents],
            r => new SessionEvent(r.Get<long>("seq"), r.Get<DateTimeOffset>("time"), r.Get<int?>("turn"), r.Get<string>("type")!,
                r.Json<System.Text.Json.JsonElement>("data")), ct);
        var draft = await connection.QueryAsync("select items from drafts where session = $1", [session],
            r => r.Json<Entry[]>("items"), ct);
        return new Seen(events, draft is [var items] ? items : [], info);
    }

    private sealed record Seen(List<SessionEvent> Events, Entry[] Draft, SessionInfo Info);
}
