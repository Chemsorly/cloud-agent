using CloudAgent.Contracts;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;

namespace CloudAgent.Api;

/// <summary>Values of variables and headers are encrypted in the database, and only the runner gets them back.</summary>
internal sealed class SettingsStore(NpgsqlDataSource database, IDataProtectionProvider protection)
{
    private readonly IDataProtector _protector = protection.CreateProtector("settings");

    public async Task<UserSettings> ForBrowserAsync(Owner owner, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        return Change(await ReadAsync(connection, owner.Id, ct), (_, v) => v with { Value = null });
    }

    /// <param name="owner">As it is stored with the session.</param>
    public async Task<UserSettings> ForRunnerAsync(NpgsqlConnection connection, string owner, CancellationToken ct) =>
        Change(await ReadAsync(connection, owner, ct), (_, v) => v with { Value = _protector.Unprotect(v.Value!) });

    /// <returns>What is wrong. Null when it is stored.</returns>
    public async Task<string?> StoreAsync(Owner owner, UserSettings settings, CancellationToken ct)
    {
        if (settings.Problem() is { } problem)
            return problem;

        await using var connection = await database.OpenConnectionAsync(ct);
        var known = new Dictionary<(string?, string), Variable>();
        Change(await ReadAsync(connection, owner.Id, ct), (server, v) => known[(server, v.Name)] = v);

        string? missing = null;
        var stored = Change(settings, (server, value) =>
        {
            if (value.Value is { } text)
                return new Variable(value.Name, _protector.Protect(text), DateTimeOffset.UtcNow);
            if (known.TryGetValue((server, value.Name), out var before))
                return before;
            missing ??= $"The value of {value.Name} is missing.";
            return value;
        });
        if (missing is not null)
            return missing;

        await connection.ExecuteAsync(
            """
            insert into settings (owner, value) values ($1, $2::json) on conflict (owner) do update set value = excluded.value
            """, [owner.Id, Sql.ToJson(stored)], ct);
        return null;
    }

    private static async Task<UserSettings> ReadAsync(NpgsqlConnection connection, string owner, CancellationToken ct) =>
        (await connection.QueryAsync("select value from settings where owner = $1", [owner], r => r.Json<UserSettings>("value"), ct))
        .SingleOrDefault() ?? UserSettings.Empty;

    /// <param name="change">Gets the name of the server, or null for a variable of its own.</param>
    private static UserSettings Change(UserSettings settings, Func<string?, Variable, Variable> change) => settings with
    {
        Servers = [.. settings.Servers.Select(s => s with { Values = s.Values is null ? null : [.. s.Values.Select(v => change(s.Name, v))] })],
        Variables = [.. settings.Variables.Select(v => change(null, v))]
    };
}
