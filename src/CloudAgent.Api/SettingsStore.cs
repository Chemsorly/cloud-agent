using System.Security.Cryptography;
using System.Text;
using CloudAgent.Contracts;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;

namespace CloudAgent.Api;

/// <summary>Values of variables and headers are encrypted in the database. Browsers only get those back that are no secret.</summary>
internal sealed class SettingsStore(NpgsqlDataSource database, IDataProtectionProvider protection)
{
    private readonly IDataProtector _protector = protection.CreateProtector("settings");

    public async Task<UserSettings> ForBrowserAsync(Owner owner, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        return Change(await ReadAsync(connection, owner.Id, ct), (_, v) => v.IsPlain == true ? Open(v) : v with { Value = null });
    }

    /// <param name="owner">As it is stored with the session.</param>
    /// <param name="servers">Those of the session, null for all. One that doesn't exist any more is left out.</param>
    public async Task<UserSettings> ForRunnerAsync(NpgsqlConnection connection, string owner, Guid[]? servers, CancellationToken ct)
    {
        var all = await ReadAsync(connection, owner, ct);
        var chosen = Change(all with { Servers = [.. all.Servers.Where(s => servers?.Contains(s.Id!.Value) != false)] }, (_, v) => Open(v));
        // What belongs to a server was chosen for this session, so it counts more than what all sessions get.
        var passed = chosen.Servers.SelectMany(s => s.Values ?? []).Where(v => v.PassedAs is not null)
            .Select(v => new Variable(v.PassedAs!, v.Token(), v.SetAt, v.IsPlain));
        return chosen with { Variables = [.. passed.Concat(chosen.Variables).DistinctBy(v => v.Name)] };
    }

    /// <returns>What is wrong. Null when it is stored.</returns>
    public async Task<string?> StoreAsync(Owner owner, UserSettings settings, CancellationToken ct)
    {
        if (settings.Problem() is { } problem)
            return problem;

        await using var connection = await database.OpenConnectionAsync(ct);
        var before = await ReadAsync(connection, owner.Id, ct);
        // A browser with an older version of the app doesn't send ids.
        settings = settings with
        {
            Servers =
            [
                .. settings.Servers.Select(s => s with
                {
                    Id = s.Id ?? before.Servers.FirstOrDefault(b => b.Name == s.Name)?.Id ?? IdOf(s.Name)
                })
            ]
        };
        if (settings.Servers.DistinctBy(s => s.Id).Count() < settings.Servers.Count)
            return "Two servers have the same id. Load the page again.";

        var known = new Dictionary<(Guid?, string), Variable>();
        Change(before, (server, v) => known[(server, v.Name)] = v);

        string? missing = null;
        var stored = Change(settings, (server, value) =>
        {
            if (value.Value is { } text)
                return value with { Value = _protector.Protect(text), SetAt = DateTimeOffset.UtcNow };
            // Not for a plain value: otherwise somebody could read a stored secret by calling it plain.
            if (value.IsPlain != true && known.TryGetValue((server, value.Name), out var old))
                return value with { Value = old.Value, SetAt = old.SetAt };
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

    /// <returns>All servers have an id.</returns>
    private static async Task<UserSettings> ReadAsync(NpgsqlConnection connection, string owner, CancellationToken ct)
    {
        var stored = (await connection.QueryAsync("select value from settings where owner = $1", [owner], r => r.Json<UserSettings>("value"), ct))
            .SingleOrDefault() ?? UserSettings.Empty;
        return stored with { Servers = [.. stored.Servers.Select(s => s with { Id = s.Id ?? IdOf(s.Name) })] };
    }

    /// <summary>For servers from before there were ids. Always the same one, until it is stored with the next change.</summary>
    private static Guid IdOf(string name) => new(SHA256.HashData(Encoding.UTF8.GetBytes(name)).AsSpan(0, 16));

    private Variable Open(Variable value) => value with { Value = _protector.Unprotect(value.Value!) };

    /// <param name="change">Gets the id of the server, or null for a variable of its own.</param>
    private static UserSettings Change(UserSettings settings, Func<Guid?, Variable, Variable> change) => settings with
    {
        Servers = [.. settings.Servers.Select(s => s with { Values = s.Values is null ? null : [.. s.Values.Select(v => change(s.Id, v))] })],
        Variables = [.. settings.Variables.Select(v => change(null, v))]
    };
}
