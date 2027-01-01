using System.Data;
using CloudAgent.Contracts;
using Npgsql;

namespace CloudAgent.Api;

/// <summary>
/// Attached files. They are in the database, because the pod may be asleep when somebody attaches one, and so the chat can show
/// them without a pod. A file is stored first, and belongs to a session as soon as a prompt names it.
/// </summary>
internal sealed class FileStore(NpgsqlDataSource database)
{
    public async Task<IResult> StoreAsync(Owner owner, Guid id, string name, HttpRequest request, CancellationToken ct)
    {
        if (request.ContentLength is not { } size)
            return Results.StatusCode(StatusCodes.Status411LengthRequired);
        if (size > AttachedFile.MostBytes)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

        await using var connection = await database.OpenConnectionAsync(ct);
        // Attached, but never sent.
        await connection.ExecuteAsync("delete from files where session is null and created_at < now() - interval '1 day'", [], ct);
        var together = (await connection.QueryAsync(
            "select coalesce(sum(size), 0)::bigint from files where owner = $1 and id <> $2", [owner.Id, id],
            r => r.GetInt64(0), ct)).Single();
        if (together + size > AttachedFile.MostBytesTogether)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);

        var content = new byte[size];
        await request.Body.ReadExactlyAsync(content, ct);
        await connection.ExecuteAsync(
            "insert into files (id, owner, name, media_type, size, content) values ($1, $2, $3, $4, $5, $6) on conflict do nothing",
            [id, owner.Id, NameOnly(name), request.ContentType ?? "application/octet-stream", size, content], ct);
        return Results.NoContent();
    }

    /// <summary>What the database knows about the files counts, not what the browser says.</summary>
    /// <returns>Null when a file is missing.</returns>
    public async Task<Prompt?> CompleteAsync(Owner owner, Prompt prompt, CancellationToken ct)
    {
        if (prompt.Files is not { Count: > 0 } files)
            return prompt;
        await using var connection = await database.OpenConnectionAsync(ct);
        var known = (await connection.QueryAsync(
            "select id, name, media_type, size from files where owner = $1 and id = any($2)", [owner.Id, files.Select(f => f.Id).ToArray()],
            r => new AttachedFile(r.Get<Guid>("id"), r.Get<string>("name")!, r.Get<string>("media_type")!, r.Get<long>("size")), ct))
            .ToDictionary(f => f.Id);
        return files.All(f => known.ContainsKey(f.Id)) ? prompt with { Files = [.. files.Select(f => known[f.Id])] } : null;
    }

    public Task SendToBrowserAsync(HttpContext context, Owner owner, Guid id) =>
        SendAsync(context, "id = $1 and owner = $2", [id, owner.Id]);

    public Task SendToRunnerAsync(HttpContext context, Guid session, Guid id) =>
        SendAsync(context, "id = $1 and session = $2", [id, session]);

    private async Task SendAsync(HttpContext context, string condition, object[] values)
    {
        var ct = context.RequestAborted;
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var command = new NpgsqlCommand($"select name, size, content from files where {condition}", connection);
        foreach (var value in values)
            command.Parameters.Add(new NpgsqlParameter { Value = value });
        await using var reader = await command.ExecuteReaderAsync(CommandBehavior.SequentialAccess, ct);
        if (!await reader.ReadAsync(ct))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        FileAnswer.Describe(context.Response, reader.GetString(0), isDownload: false);
        context.Response.ContentLength = reader.GetInt64(1);
        await using var content = await reader.GetStreamAsync(2, ct);
        await content.CopyToAsync(context.Response.Body, ct);
    }

    private static string NameOnly(string name)
    {
        var last = new string([.. name.Split('/', '\\')[^1].Where(c => !char.IsControl(c))]).Trim();
        return last is "" or "." or ".." ? "file" : last.Length > 150 ? last[^150..] : last;
    }
}
