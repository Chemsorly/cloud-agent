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

    /// <summary>A long history isn't sent at once. Whoever scrolls up gets more.</summary>
    private const int PageSize = 300;

    /// <summary>Proxies close connections that are silent, and the browser needs to know that the line is still there.</summary>
    private static readonly TimeSpan SignOfLife = TimeSpan.FromSeconds(15);

    /// <param name="after">Null to begin with the newest entries.</param>
    /// <returns>Null when there is no such session.</returns>
    public async Task<IResult?> OpenAsync(Owner owner, Guid session, long? after, CancellationToken ct) =>
        await LookAsync(owner, session, long.MaxValue, ct) is { } seen
            ? TypedResults.ServerSentEvents(FollowAsync(owner, session, after ?? Math.Max(0, seen.Info.LastSeq - PageSize), ct))
            : null;

    /// <returns>Null when there is no such session.</returns>
    public async Task<EventPage?> ReadBeforeAsync(Owner owner, Guid session, long before, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        if (await sessions.ReadAsync(connection, "id = $1 and owner = $2 and deleted_at is null", [session, owner.Id], ct) is [])
            return null;
        return new EventPage(await ReadEventsAsync(connection, "seq < $2 and seq >= $2 - $3", session, before, PageSize, ct));
    }

    private async IAsyncEnumerable<SseItem<string>> FollowAsync(
        Owner owner, Guid session, long after, [EnumeratorCancellation] CancellationToken ct)
    {
        // An open stream must not hold up the end of the API. The browser connects to another replica.
        using var ending = CancellationTokenSource.CreateLinkedTokenSource(ct, lifetime.ApplicationStopping);
        using var subscription = news.Subscribe(session);
        var known = new Known();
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

            if (seen.Events is [.., var last])
                after = last.Seq;
            if (seen.Events.Count == MostEvents)
            {
                // There is more. The draft belongs to the end of the log.
                yield return new SseItem<string>(Sql.ToJson(new StreamPart(seen.Events)));
                continue;
            }
            var part = known.Change(seen);
            if (part is not { Events: [], Draft: null, Session: null })
                yield return new SseItem<string>(Sql.ToJson(part));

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
        if (await sessions.ReadAsync(connection, "id = $1 and owner = $2 and deleted_at is null", [session, owner.Id], ct) is not [var info])
            return null;
        var events = await ReadEventsAsync(connection, "seq > $2", session, after, MostEvents, ct);
        var draft = await connection.QueryAsync("select items from drafts where session = $1", [session],
            r => r.Json<Entry[]>("items"), ct);
        return new Seen(events, draft is [var items] ? items : [], info);
    }

    private static Task<List<SessionEvent>> ReadEventsAsync(
        NpgsqlConnection connection, string condition, Guid session, long seq, int most, CancellationToken ct) =>
        connection.QueryAsync(
            $"select seq, time, turn, type, data from events where session = $1 and {condition} order by seq limit $3",
            [session, seq, (long)most],
            r => new SessionEvent(r.Get<long>("seq"), r.Get<DateTimeOffset>("time"), r.Get<int?>("turn"), r.Get<string>("type")!,
                r.Json<System.Text.Json.JsonElement>("data")), ct);

    private sealed record Seen(List<SessionEvent> Events, Entry[] Draft, SessionInfo Info);

    /// <summary>What the browser has already.</summary>
    private sealed class Known
    {
        private string? _draft;
        private string? _info;

        /// <returns>The new entries, and draft and state only when they are different from last time.</returns>
        public StreamPart Change(Seen seen)
        {
            var (draft, info) = (Sql.ToJson(seen.Draft), Sql.ToJson(seen.Info));
            var part = new StreamPart(seen.Events, draft == _draft ? null : seen.Draft, info == _info ? null : seen.Info);
            (_draft, _info) = (draft, info);
            return part;
        }
    }
}
