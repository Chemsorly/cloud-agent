using CloudAgent.Contracts;
using Npgsql;

namespace CloudAgent.Api;

/// <summary>What browsers do with the files of sessions as a whole. A new one is made by <see cref="SessionStore"/>, with its first session.</summary>
internal sealed class StorageStore(NpgsqlDataSource database)
{
    public async Task<IReadOnlyList<StorageInfo>> ListAsync(Owner owner, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        return await connection.QueryAsync(
            """
            select id, size_gi, root, shared, used, created_at, coalesce(name,
                (select name from sessions where storage = storages.id and deleted_at is null order by created_at limit 1)) as name
            from storages where owner = $1 and deleted_at is null order by created_at desc
            """, [owner.Id], row => new StorageInfo(row.Get<Guid>("id"), row.Get<int>("size_gi"), row.Get<bool>("root"),
                row.Get<DateTimeOffset>("created_at"), row.Get<string>("name"), row.Get<int?>("used"),
                row.Get<bool>("shared") ? true : null), ct);
    }

    /// <summary>Empty: it is called like its oldest session again.</summary>
    public async Task<Outcome> RenameAsync(Owner owner, Guid id, string? name, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        var renamed = await connection.ExecuteAsync("update storages set name = $3 where id = $1 and owner = $2 and deleted_at is null",
            [id, owner.Id, OneLine.Of(name ?? "")], ct);
        return renamed == 0 ? Outcome.NotFound : Outcome.Done;
    }

    /// <summary>The Controller removes the drive, and after that <see cref="ControllerStore"/> the row.</summary>
    /// <returns><see cref="Outcome.Conflict"/> as long as a session works with it.</returns>
    public async Task<Outcome> DeleteAsync(Owner owner, Guid id, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        // A new session locks it too. So it either comes first and is seen below, or finds the storage deleted.
        if (await connection.QueryAsync("select id from storages where id = $1 and owner = $2 and deleted_at is null for update",
                [id, owner.Id], r => r.GetGuid(0), ct) is [])
            return Outcome.NotFound;
        var deleted = await connection.ExecuteAsync(
            """
            update storages set deleted_at = now()
            where id = $1 and not exists (select from sessions where storage = $1 and deleted_at is null)
            """, [id], ct);
        await transaction.CommitAsync(ct);
        return deleted == 0 ? Outcome.Conflict : Outcome.Done;
    }
}
