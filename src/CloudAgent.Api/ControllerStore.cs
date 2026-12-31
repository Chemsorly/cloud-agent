using CloudAgent.Contracts;
using Npgsql;

namespace CloudAgent.Api;

/// <summary>
/// Postgres decides which sessions are awake, the cluster follows. The rules are here, and they run whenever the Controller asks.
/// The Controller knows nothing about turns.
/// </summary>
internal sealed class ControllerStore(NpgsqlDataSource database, SessionKeys keys, ApiSettings settings)
{
    public async Task<ControllerPlan> CompareAsync(ControllerReport report, CancellationToken ct)
    {
        await LetIdleSessionsSleepAsync(report, ct);

        // Without a lock first: most of the time nothing has changed.
        var seen = report.Sessions.ToDictionary(s => s.SessionId);
        foreach (var known in await ReadAsync(ct))
        {
            var now = seen.GetValueOrDefault(known.Id) ?? new SeenSession(known.Id, PodState.None, HasDrive: false);
            if (IsNews(known, now))
                await StoreAsync(now, ct);
        }

        return new ControllerPlan([.. (await ReadAsync(ct)).Select(s => new WantedSession(
            s.Id, s.Awake ? WantedState.Awake : WantedState.Asleep, s.Agent, s.Machine, s.Awake ? keys.For(s.Id) : null))]);
    }

    /// <summary>
    /// One conditional update: a prompt that arrives at the same moment either comes first, and the session stays awake, or it
    /// comes second and wakes the session up again. The runner is refused from then on, so it can't take that prompt into a pod
    /// that is about to be deleted. A turn that only waits for an answer counts as idle.
    /// </summary>
    private async Task LetIdleSessionsSleepAsync(ControllerReport report, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        var outdated = report.Sessions.Where(s => s.Outdated == true).Select(s => s.SessionId).ToArray();
        await connection.ExecuteAsync(
            """
            with slept as (
                update sessions set awake = false, runner_start = null
                where awake and (open_turn is null or cardinality(open_askings) > 0)
                    and last_activity < now() - case when id = any($1) then $3 else $2 end
                    and not exists (select from inbox where session = sessions.id and state = 'waiting' and kind = 'Prompt')
                returning id)
            select pg_notify('session', id::text) from slept
            """, [outdated, settings.IdleTime, settings.IdleTimeOutdated], ct);
    }

    private static bool IsNews(Known known, SeenSession now) =>
        known.PodState != now.Pod || known.Url != UrlOf(now) || known.Problem != now.Problem?.ToString() || known.Detail != now.Detail
        || (now.OutOfMemoryAt is not null && !IsSame(now.OutOfMemoryAt, known.MemoryOutAt))
        || (known.Machine.Architecture is null && now.Architecture is not null)
        || (known.HasRunner && now.Pod == PodState.None);

    private async Task StoreAsync(SeenSession now, CancellationToken ct)
    {
        await using var session = await LockedSession.OpenAsync(database, now.SessionId, owner: null, ct);
        if (session is null)
            return;

        if (now.OutOfMemoryAt is { } ranOut && !IsSame(ranOut, session.MemoryOutAt))
        {
            session.MemoryOutAt = ranOut;
            await session.ExplainInterruptionAsync(ranOut, ct);
        }

        if (now.Pod == PodState.None)
        {
            await session.InterruptAsync(ct);
            session.RunnerStart = null;
        }

        session.PodState = now.Pod;
        session.PodProblem = now.Problem;
        session.PodDetail = now.Detail;
        session.RunnerUrl = UrlOf(now);
        // The home directory now holds programs for this processor.
        if (session.Machine.Architecture is null && now.Architecture is not null)
            session.Machine = session.Machine with { Architecture = now.Architecture };
        await session.SaveAsync(ct);
    }

    private async Task<List<Known>> ReadAsync(CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        return await connection.QueryAsync(
            """
            select id, agent, machine, awake, runner_start, runner_url, pod_state, pod_problem, pod_detail, memory_out_at
            from sessions
            """, [], row => new Known(
                row.Get<Guid>("id"), row.Get<string>("agent")!, row.Json<Machine>("machine"), row.Get<bool>("awake"),
                row.Get<Guid?>("runner_start") is not null, row.Get<string>("runner_url"),
                Enum.Parse<PodState>(row.Get<string>("pod_state")!), row.Get<string>("pod_problem"), row.Get<string>("pod_detail"),
                row.Get<DateTimeOffset?>("memory_out_at")), ct);
    }

    private static string? UrlOf(SeenSession session) => session.Pod == PodState.Ready ? session.Address : null;

    /// <summary>Postgres keeps fewer digits.</summary>
    private static bool IsSame(DateTimeOffset? a, DateTimeOffset? b) => a - b is { } gap && gap.Duration() < TimeSpan.FromMilliseconds(1);

    private sealed record Known(
        Guid Id, string Agent, Machine Machine, bool Awake, bool HasRunner, string? Url, PodState PodState, string? Problem,
        string? Detail, DateTimeOffset? MemoryOutAt);
}
