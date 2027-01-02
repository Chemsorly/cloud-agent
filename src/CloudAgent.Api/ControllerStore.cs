using CloudAgent.Contracts;
using Npgsql;

namespace CloudAgent.Api;

/// <summary>
/// Postgres decides which sessions are awake, the cluster follows. The rules are here, and they run whenever the Controller asks.
/// The Controller knows nothing about turns.
/// </summary>
internal sealed class ControllerStore(NpgsqlDataSource database, SessionKeys keys, ApiSettings settings, RunnerCaller runners)
{
    /// <summary>Longer than it takes one Controller to follow another.</summary>
    private static readonly TimeSpan DeletionPause = TimeSpan.FromSeconds(30);

    public async Task<ControllerPlan> CompareAsync(ControllerReport report, CancellationToken ct)
    {
        await LetIdleSessionsSleepAsync(report, ct);
        await RestartAsync(ct);
        await PassStoragesOnAsync(ct);
        await ForgetAsync(report, ct);

        // Without a lock first: most of the time nothing has changed.
        var seen = report.Sessions.ToDictionary(s => s.SessionId);
        foreach (var known in await ReadAsync(ct))
        {
            var now = seen.GetValueOrDefault(known.Id) ?? new SeenSession(known.Id, PodState.None, HasDrive: false);
            if (IsNews(known, now))
                await StoreAsync(now, ct);
        }

        var sessions = await ReadAsync(ct);
        Metrics.Report(sessions.Where(s => s.State != WantedState.Deleted)
            .Select(s => s.State == WantedState.Asleep ? "asleep" : s.PodState == PodState.CantStart ? "cant_start" : "awake"));
        return new ControllerPlan(await PlanAsync(report, sessions, ct));
    }

    private async Task<List<WantedSession>> PlanAsync(ControllerReport report, List<Known> sessions, CancellationToken ct)
    {
        var withPod = report.Sessions.Where(s => s.Pod != PodState.None).Select(s => s.SessionId).ToHashSet();
        var byStorage = sessions.ToLookup(s => s.Storage);
        WantedState StateFor(Known session) => session.State switch
        {
            // The drive has to outlive every pod that uses it.
            WantedState.Deleted when session is not { HasOwnStorage: true, IsStorageDeleted: true } || byStorage[session.Storage].Count() > 1 =>
                WantedState.Asleep,
            WantedState.Awake when !session.IsShared && (session.Holder != session.Id
                || byStorage[session.Storage].Any(other => other.Id != session.Id && withPod.Contains(other.Id))) => WantedState.Asleep,
            // The Controller is older than this, and would start it with an empty drive. It is replaced soon.
            WantedState.Awake when !session.HasOwnStorage && report.TakesStorage != true => WantedState.Unknown,
            var state => state
        };

        var plan = sessions.Select(s => (Session: s, State: StateFor(s))).Select(s => new WantedSession(
            s.Session.Id, s.State, s.Session.Agent, s.Session.Machine, s.State == WantedState.Awake ? keys.For(s.Session.Id) : null,
            s.Session.Storage, s.Session.IsShared ? true : null)).ToList();

        // Storages without a session any more. Only the id counts.
        await using var connection = await database.OpenConnectionAsync(ct);
        plan.AddRange(await connection.QueryAsync(
            """
            select id from storages where deleted_at is not null
                and not exists (select from sessions where storage = storages.id or id = storages.id)
            """, [], r => new WantedSession(r.GetGuid(0), WantedState.Deleted, "", settings.DefaultMachine, null, r.GetGuid(0)), ct));
        return plan;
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
                    and last_activity < now() - least(case when id = any($1) then $3 else $2 end, case when exists (
                        select from storages join sessions as waiting on waiting.storage = storages.id
                        where holder = sessions.id and not shared and waiting.id <> sessions.id and waiting.awake) then $4 end)
                    and not exists (select from inbox where session = sessions.id and state = 'waiting' and kind = 'Prompt')
                returning id)
            select pg_notify('session', id::text) from slept
            """, [outdated, settings.IdleTime, settings.IdleTimeOutdated, settings.IdleTimeWanted], ct);
    }

    /// <summary>The turn that was running with the old machine is over.</summary>
    private async Task RestartAsync(CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await connection.ExecuteAsync(
            """
            with restarted as (
                update sessions set restart = 'Now', runner_start = null where restart = 'AfterTurn' and open_turn is null returning id)
            select pg_notify('session', id::text) from restarted
            """, [], ct);
    }

    /// <summary>
    /// When the session that has a storage is asleep, the one that has waited longest gets it. Nobody is thrown out: if the one that has it
    /// hangs, people stop or delete it.
    /// </summary>
    private async Task PassStoragesOnAsync(CancellationToken ct)
    {
        const string condition =
            """
            not shared and exists (select from sessions where storage = storages.id and awake)
                and not exists (select from sessions where id = storages.holder and awake)
            """;
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        // First the lock, then another look: the one that has it may have woken up, and its runner may just be starting.
        var free = await connection.QueryAsync($"select id from storages where {condition} for update", [], r => r.GetGuid(0), ct);
        if (free is [])
            return;
        await connection.ExecuteAsync(
            $"""
             with passed as (
                 update storages set holder = (select id from sessions where storage = storages.id and awake order by woken_at nulls first, id limit 1)
                 where id = any($1) and {condition} returning holder)
             select pg_notify('session', holder::text) from passed
             """, [free.ToArray()], ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// The last step of a deletion. Not at once: another Controller that is just being replaced may have started a pod that isn't
    /// in this report yet.
    /// </summary>
    private async Task ForgetAsync(ControllerReport report, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await connection.ExecuteAsync("delete from sessions where deleted_at < now() - $1::interval and not id = any($2)",
            [DeletionPause, report.Sessions.Where(s => s.Pod != PodState.None).Select(s => s.SessionId).ToArray()], ct);
        await connection.ExecuteAsync(
            """
            delete from storages where deleted_at < now() - $1::interval and not id = any($2)
                and not exists (select from sessions where storage = storages.id)
            """, [DeletionPause, report.Sessions.Select(s => s.SessionId).ToArray()], ct);
    }

    private static bool IsNews(Known known, SeenSession now) =>
        known.PodState != now.Pod || known.Url != UrlOf(now) || known.Problem != now.Problem?.ToString() || known.Detail != now.Detail
        || (now.OutOfMemoryAt is not null && !IsSame(now.OutOfMemoryAt, known.MemoryOutAt))
        || ((known.HasRunner || known.IsRestarting) && now.Pod == PodState.None);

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
            session.Restart = null;
        }

        var isFailure = now.Pod == PodState.CantStart && session.PodState != PodState.CantStart;
        session.PodState = now.Pod;
        session.PodProblem = now.Problem;
        session.PodDetail = now.Detail;
        var canBeCalled = session.RunnerUrl is null && UrlOf(now) is not null;
        session.RunnerUrl = UrlOf(now);
        await session.SaveAsync(ct);
        if (isFailure)
            Metrics.StartFailed(now.Problem);
        // Nobody could tell it about what has arrived since its start.
        if (canBeCalled)
            _ = runners.LookAsync(now.SessionId);
    }

    private async Task<List<Known>> ReadAsync(CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        return await connection.QueryAsync(
            """
            select sessions.*, storages.size_gi as storage_size, storages.root as storage_root, holder, shared, storages.deleted_at as storage_deleted_at
            from sessions join storages on storages.id = storage
            """, [], row => new Known(
                row.Get<Guid>("id"), row.Get<string>("agent")!, LockedSession.MachineOf(row), StateOf(row),
                row.Get<Guid?>("runner_start") is not null, row.Get<string>("restart") is not null, row.Get<string>("runner_url"),
                Enum.Parse<PodState>(row.Get<string>("pod_state")!), row.Get<string>("pod_problem"), row.Get<string>("pod_detail"),
                row.Get<DateTimeOffset?>("memory_out_at"), row.Get<Guid>("storage"), row.Get<Guid>("holder"),
                row.Get<bool>("shared"), row.Get<DateTimeOffset?>("storage_deleted_at") is not null), ct);
    }

    /// <summary>For a restart the pod only has to go. When it is gone, the session wants to be awake again.</summary>
    private static WantedState StateOf(NpgsqlDataReader row) =>
        row.Get<DateTimeOffset?>("deleted_at") is not null ? WantedState.Deleted
        : row.Get<bool>("awake") && row.Get<string>("restart") != nameof(Restart.Now) ? WantedState.Awake
        : WantedState.Asleep;

    private static string? UrlOf(SeenSession session) => session.Pod == PodState.Ready ? session.Address : null;

    /// <summary>Postgres keeps fewer digits.</summary>
    private static bool IsSame(DateTimeOffset? a, DateTimeOffset? b) => a - b is { } gap && gap.Duration() < TimeSpan.FromMilliseconds(1);

    private sealed record Known(
        Guid Id, string Agent, Machine Machine, WantedState State, bool HasRunner, bool IsRestarting, string? Url, PodState PodState, string? Problem,
        string? Detail, DateTimeOffset? MemoryOutAt, Guid Storage, Guid Holder, bool IsShared, bool IsStorageDeleted)
    {
        public bool HasOwnStorage => Id == Storage;
    }
}
