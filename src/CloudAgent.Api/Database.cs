using Npgsql;

namespace CloudAgent.Api;

/// <summary>Brings the schema up to date with the numbered scripts in <c>Schema</c>. They are never changed once released.</summary>
internal static class Database
{
    private const long Lock = 7_224_001;

    public static async Task UpdateAsync(NpgsqlDataSource database, CancellationToken ct = default)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        // The other replicas wait here and then find nothing left to do.
        await connection.ExecuteAsync("select pg_advisory_xact_lock($1)", [Lock], ct);
        await connection.ExecuteAsync("create table if not exists schema_scripts (name text primary key)", [], ct);
        var done = await connection.QueryAsync("select name from schema_scripts", [], r => r.GetString(0), ct);

        var assembly = typeof(Database).Assembly;
        foreach (var name in assembly.GetManifestResourceNames().Where(n => n.EndsWith(".sql")).Except(done).Order())
        {
            using var script = new StreamReader(assembly.GetManifestResourceStream(name)!);
            await connection.ExecuteAsync(await script.ReadToEndAsync(ct), [], ct);
            await connection.ExecuteAsync("insert into schema_scripts values ($1)", [name], ct);
        }
        await transaction.CommitAsync(ct);
    }
}
