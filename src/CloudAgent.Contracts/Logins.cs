namespace CloudAgent.Contracts;

/// <summary>Whose login an agent works with. The own one of a person counts more than the one of the installation.</summary>
public enum LoginSource { Unknown, None, Installation, Own }

public enum LoginKind { Unknown, Subscription, ApiKey }

/// <param name="Kind">Only known for an own one, like <paramref name="SetAt"/>.</param>
public sealed record AgentLogin(LoginSource Source, LoginKind? Kind = null, DateTimeOffset? SetAt = null);

/// <summary>A login of one's own. It never comes back to a browser.</summary>
public sealed record NewLogin(LoginKind Kind, string Value)
{
    /// <summary>The environment variable an agent reads it from.</summary>
    /// <returns>Null when the agent can't use this kind.</returns>
    public static string? VariableOf(string agent, LoginKind kind) => (agent, kind) switch
    {
        ("claude", LoginKind.Subscription) => "CLAUDE_CODE_OAUTH_TOKEN",
        ("claude", LoginKind.ApiKey) => "ANTHROPIC_API_KEY",
        ("opencode", LoginKind.ApiKey) => "COMMANDCODE_API_KEY",
        _ => null
    };
}
