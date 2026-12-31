using CloudAgent.Contracts;
using Npgsql;

namespace CloudAgent.Api;

/// <summary>What the Controller sees, and what it should make of it.</summary>
internal sealed class ControllerStore(NpgsqlDataSource database, SessionKeys keys)
{
    public async Task<ControllerPlan> CompareAsync(ControllerReport report, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        foreach (var seen in report.Sessions)
            await connection.ExecuteAsync(
                "update sessions set runner_url = $2 where id = $1 and runner_url is distinct from $2",
                [seen.SessionId, seen.Pod == PodState.Ready ? seen.Address : null], ct);

        return new ControllerPlan(await connection.QueryAsync("select id, awake, agent, machine from sessions", [], row =>
        {
            var (id, awake) = (row.Get<Guid>("id"), row.Get<bool>("awake"));
            return new WantedSession(id, awake ? WantedState.Awake : WantedState.Asleep, row.Get<string>("agent")!,
                row.Json<Machine>("machine"), awake ? keys.For(id) : null);
        }, ct));
    }
}
