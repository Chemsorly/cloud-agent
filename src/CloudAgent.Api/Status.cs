using CloudAgent.Contracts;
using Npgsql;

namespace CloudAgent.Api;

/// <summary>Numbers for a dashboard, over the sessions of all people. Only numbers: nothing says whose they are.</summary>
internal static class Status
{
    public static void MapStatus(this WebApplication app, ApiSettings settings)
    {
        // Without a key the address doesn't exist.
        if (settings.StatusKey.Length == 0)
            return;

        app.MapGet(Routes.StatusSummary, async (HttpContext context, NpgsqlDataSource database, CancellationToken ct) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            await using var connection = await database.OpenConnectionAsync(ct);
            // The states of SessionStore.State, so both have to change together.
            var rows = await connection.QueryAsync(
                """
                select count(*) filter (where awake and not needs_you and (runner_start is null or open_turn is not null))::int
                           as working,
                       count(*) filter (where needs_you)::int as needs_you,
                       count(*) filter (where awake)::int as awake,
                       count(*) filter (where not awake)::int as asleep
                from (select awake, runner_start, open_turn,
                             case when awake then pod_state = 'CantStart' or (runner_start is not null and cardinality(open_askings) > 0)
                                  else cardinality(open_askings) > 0 end as needs_you
                      from sessions where deleted_at is null) as counted
                """, [], row => new StatusSummary(
                    row.Get<int>("working"), row.Get<int>("needs_you"), row.Get<int>("awake"), row.Get<int>("asleep")), ct);
            return rows.Single();
        }).WithMetadata(new CallerMetadata(Caller.Dashboard));
    }
}
