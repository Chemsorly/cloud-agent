using Npgsql;

namespace CloudAgent.Api;

internal static class Health
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(2);

    /// <summary>Good when the database answers.</summary>
    public static void MapHealth(this WebApplication app) =>
        app.MapGet("/health", async (NpgsqlDataSource database, CancellationToken ct) =>
        {
            try
            {
                using var patience = CancellationTokenSource.CreateLinkedTokenSource(ct);
                patience.CancelAfter(Patience);
                await using var connection = await database.OpenConnectionAsync(patience.Token);
                await connection.ExecuteAsync("select 1", [], patience.Token);
                return Results.Text("ok");
            }
            catch (Exception ex) when (ex is NpgsqlException or OperationCanceledException or TimeoutException)
            {
                return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
            }
        }).WithMetadata(new CallerMetadata(Caller.Anyone));
}
