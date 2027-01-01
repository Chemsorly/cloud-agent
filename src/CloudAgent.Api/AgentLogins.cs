using CloudAgent.Contracts;
using Microsoft.AspNetCore.DataProtection;
using Npgsql;

namespace CloudAgent.Api;

/// <summary>
/// What agents work with: an own login of a person, encrypted in the database, or else the one of the installation, from the settings.
/// No browser gets any of them.
/// </summary>
internal sealed class AgentLogins(NpgsqlDataSource database, IDataProtectionProvider protection, ApiSettings settings)
{
    public const string Missing = "There is no login for this agent. Add yours in the settings.";
    private const string NotPossible = "This is not a possible login.";
    private const int MostText = 10_000;

    private readonly IDataProtector _protector = protection.CreateProtector("logins");

    /// <summary>The agents of this installation, with the login that counts for this person, and its limits.</summary>
    public async Task<IReadOnlyList<AgentInfo>> ForBrowserAsync(NpgsqlConnection connection, Owner owner, CancellationToken ct)
    {
        var known = await connection.QueryAsync(
            "select agent, id, kind, set_at, account, limits_at from logins where owner = '' or owner = $1 and id is not null", [owner.Id],
            r => (IsOwn: r.Get<Guid?>("id") is not null, Agent: new AgentInfo(
                r.Get<string>("agent")!, r.Get<string>("account") is null ? null : r.Json<Account>("account"), r.Get<DateTimeOffset?>("limits_at"),
                r.Get<string>("kind") is { } kind
                    ? new AgentLogin(LoginSource.Own, Enum.Parse<LoginKind>(kind), r.Get<DateTimeOffset?>("set_at"))
                    : new AgentLogin(LoginSource.Installation))), ct);
        return
        [
            .. settings.Agents.Select(agent =>
                known.Find(k => k.IsOwn && k.Agent.Id == agent).Agent
                ?? (OfInstallation(agent).Count == 0 ? new AgentInfo(agent, Login: new AgentLogin(LoginSource.None))
                    : known.Find(k => k.Agent.Id == agent).Agent ?? new AgentInfo(agent, Login: new AgentLogin(LoginSource.Installation))))
        ];
    }

    /// <param name="owner">As it is stored with the session.</param>
    /// <returns>The id of an own login, and the variables for the agent. They are empty when there is no login at all.</returns>
    public async Task<(Guid? Own, IReadOnlyList<Variable> Variables)> ForRunnerAsync(
        NpgsqlConnection connection, string owner, string agent, CancellationToken ct)
    {
        var own = await connection.QueryAsync("select id, kind, value from logins where owner = $1 and agent = $2 and id is not null", [owner, agent],
            r => (r.Get<Guid?>("id"), (IReadOnlyList<Variable>)
            [
                new Variable(NewLogin.VariableOf(agent, Enum.Parse<LoginKind>(r.Get<string>("kind")!))!, _protector.Unprotect(r.Get<string>("value")!))
            ]), ct);
        return own is [var login] ? login : (null, OfInstallation(agent));
    }

    public async Task<bool> IsMissingAsync(NpgsqlConnection connection, string owner, string agent, CancellationToken ct) =>
        OfInstallation(agent).Count == 0 && await connection.QueryAsync(
            "select 1 from logins where owner = $1 and agent = $2 and id is not null", [owner, agent], _ => true, ct) is [];

    /// <summary>What a running agent was started with.</summary>
    /// <param name="own">As it is stored with the session.</param>
    public LoginSource SourceOf(string agent, Guid? own) =>
        own is not null ? LoginSource.Own : OfInstallation(agent).Count > 0 ? LoginSource.Installation : LoginSource.None;

    /// <returns>What is wrong. Null when it is stored.</returns>
    public async Task<string?> StoreAsync(Owner owner, string agent, NewLogin login, CancellationToken ct)
    {
        // No login has a space in it, but a terminal breaks a long one into lines.
        var value = string.Concat((login.Value ?? "").Where(c => !char.IsWhiteSpace(c)));
        if (!settings.Agents.Contains(agent) || NewLogin.VariableOf(agent, login.Kind) is null || value.Length is 0 or > MostText)
            return NotPossible;

        await ChangeAsync(
            """
            insert into logins (owner, agent, id, kind, value, set_at) values ($1, $2, $3, $4, $5, now())
            on conflict (owner, agent) do update set id = excluded.id, kind = excluded.kind, value = excluded.value, set_at = excluded.set_at,
                account = null, updated_at = null, limits_at = null
            """, [owner.Id, agent, Guid.NewGuid(), $"{login.Kind}", _protector.Protect(value)], ct);
        return null;
    }

    public Task RemoveAsync(Owner owner, string agent, CancellationToken ct) =>
        ChangeAsync("delete from logins where owner = $1 and agent = $2", [owner.Id, agent], ct);

    /// <summary>Belongs to the login the agent was started with, which may not be the one that counts now, or not exist any more.</summary>
    public static async Task ReportAsync(LockedSession session, RunnerEvent entry, Account account, CancellationToken ct)
    {
        if (session.Login is null)
            await session.Connection.ExecuteAsync(
                "insert into logins (owner, agent) values ('', $1) on conflict do nothing", [session.Agent], ct);
        // What a new pod doesn't know yet must not wipe what another one has found out.
        await session.Connection.ExecuteAsync(
            """
            update logins set
                account = coalesce(account || case when $6 then report else report - 'login' end, report),
                updated_at = $4,
                limits_at = case when $5 and report->'limits' is distinct from account->'limits' then $4 else limits_at end
            from (select jsonb_strip_nulls($3::jsonb) as report) as new
            where case when $1::uuid is null then owner = '' and agent = $2 else id = $1 end and (updated_at is null or updated_at <= $4)
            """,
            [
                session.Login, session.Agent, entry.Data.GetRawText(), entry.Time.ToUniversalTime(), account.Limits is not null,
                account.Login != LoginState.Unknown
            ], ct);
    }

    private List<Variable> OfInstallation(string agent) =>
        [.. (settings.Logins.GetValueOrDefault(agent) ?? []).Where(v => v.Value.Length > 0).Select(v => new Variable(v.Key, v.Value))];

    /// <summary>The news are about no session, so only the lists look, and they have the logins.</summary>
    private async Task ChangeAsync(string sql, object?[] values, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await connection.ExecuteAsync(sql, values, ct);
        await connection.ExecuteAsync("select pg_notify('session', $1)", [$"{Guid.Empty}"], ct);
    }
}
