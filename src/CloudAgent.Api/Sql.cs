using System.Text.Json;
using CloudAgent.Contracts;
using Npgsql;

namespace CloudAgent.Api;

/// <summary>Short forms for plain SQL. Values are always parameters: <c>$1</c>, <c>$2</c> and so on.</summary>
internal static class Sql
{
    public static async Task<int> ExecuteAsync(
        this NpgsqlConnection connection, string sql, object?[] values, CancellationToken ct)
    {
        await using var command = Command(connection, sql, values);
        return await command.ExecuteNonQueryAsync(ct);
    }

    public static async Task<List<T>> QueryAsync<T>(
        this NpgsqlConnection connection, string sql, object?[] values, Func<NpgsqlDataReader, T> read, CancellationToken ct)
    {
        await using var command = Command(connection, sql, values);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<T>();
        while (await reader.ReadAsync(ct))
            rows.Add(read(reader));
        return rows;
    }

    /// <summary>The value of a column, or null.</summary>
    public static T? Get<T>(this NpgsqlDataReader reader, string column)
    {
        var index = reader.GetOrdinal(column);
        return reader.IsDBNull(index) ? default : reader.GetFieldValue<T>(index);
    }

    public static T Json<T>(this NpgsqlDataReader reader, string column) =>
        JsonSerializer.Deserialize<T>(reader.GetString(reader.GetOrdinal(column)), ContractJson.Options)!;

    public static string ToJson<T>(T value) => JsonSerializer.Serialize(value, ContractJson.Options);

    private static NpgsqlCommand Command(NpgsqlConnection connection, string sql, object?[] values)
    {
        var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values)
            command.Parameters.Add(new NpgsqlParameter { Value = value ?? DBNull.Value });
        return command;
    }
}
