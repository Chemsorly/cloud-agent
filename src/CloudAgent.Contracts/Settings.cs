using System.Text.RegularExpressions;

namespace CloudAgent.Contracts;

/// <summary>What a person has set up. Counts from the next start of a pod.</summary>
/// <param name="Instructions">Markdown, read by every agent first.</param>
/// <param name="Servers">A session gets those that were chosen for it.</param>
/// <param name="Variables">Environment variables of all sessions, for example a token.</param>
public sealed partial record UserSettings(string Instructions, IReadOnlyList<McpServer> Servers, IReadOnlyList<Variable> Variables)
{
    private const int MostText = 100_000;

    public static UserSettings Empty { get; } = new("", [], []);

    /// <summary>Checked by the page and the API.</summary>
    /// <returns>What is wrong, in a sentence for people. Null when it is fine.</returns>
    public string? Problem()
    {
        if (Instructions.Length > MostText)
            return "The instructions are too long.";
        if (Servers.Select(ProblemWith).FirstOrDefault(p => p is not null) is { } problem)
            return problem;
        var variables = Variables.Select(v => v.Name).Concat(Servers.SelectMany(s => s.Values ?? []).Select(v => v.PassedAs).OfType<string>()).ToList();
        if (variables.Find(v => !VariableName().IsMatch(v)) is { } wrong)
            return $"\"{wrong}\" can't be the name of a variable. Use letters, digits and _.";
        if (variables.Find(v => v is "HOME" or "PATH") is { } ours)
            return $"{ours} belongs to the session and can't be changed.";
        return Twice(Servers.Select(s => s.Name)) ?? Twice(Variables.Select(v => v.Name))
            ?? Servers.Select(s => Twice((s.Values ?? []).Select(v => v.Name))).FirstOrDefault(p => p is not null);
    }

    private static string? ProblemWith(McpServer server)
    {
        var isCommand = server.Transport == McpTransport.Stdio;
        if (!ServerName().IsMatch(server.Name))
            return $"\"{server.Name}\" can't be the name of a server. Use letters, digits, - and _.";
        if (string.IsNullOrWhiteSpace(server.Target))
            return $"The server {server.Name} needs {(isCommand ? "a command" : "an address")}.";
        if (!isCommand && !(Uri.TryCreate(server.Target, UriKind.Absolute, out var address) && address.Scheme is "http" or "https"))
            return $"The address of {server.Name} has to begin with https:// or http://.";
        if (server.Instructions?.Length > MostText)
            return $"The instructions for {server.Name} are too long.";
        var possible = isCommand ? VariableName() : HeaderName();
        return server.Values?.FirstOrDefault(v => !possible.IsMatch(v.Name)) is { } wrong ? $"\"{wrong.Name}\" is not a possible name." : null;
    }

    private static string? Twice(IEnumerable<string> names) =>
        names.GroupBy(n => n, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1) is { } twice
            ? $"\"{twice.Key}\" is there twice."
            : null;

    [GeneratedRegex(@"^[A-Za-z0-9_-]{1,64}\z")]
    private static partial Regex ServerName();

    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,127}\z")]
    private static partial Regex VariableName();

    [GeneratedRegex(@"^[A-Za-z0-9_.-]{1,127}\z")]
    private static partial Regex HeaderName();
}

/// <param name="Target">The command with its arguments for <see cref="McpTransport.Stdio"/>, otherwise the address.</param>
/// <param name="Values">Environment variables of the command, or headers for the address.</param>
/// <param name="Id">Made by the browser. Sessions remember it, so the name can change.</param>
/// <param name="Instructions">What the agent should know about it, as Markdown. Added to the system prompt of the sessions that have this server.</param>
public sealed record McpServer(
    string Name, McpTransport Transport, string Target, IReadOnlyList<Variable>? Values = null, Guid? Id = null, string? Instructions = null);

public enum McpTransport { Unknown, Stdio, Http, Sse }

/// <param name="Value">
/// A browser only gets it when it is plain. From a browser, null means: as it is stored. The runner gets all values.
/// </param>
/// <param name="IsPlain">True when it is no secret.</param>
/// <param name="PassedAs">
/// For a value of a server: the agent gets it as an environment variable with this name too, for example <c>GH_TOKEN</c> for <c>git</c>.
/// </param>
public sealed record Variable(
    string Name, string? Value = null, DateTimeOffset? SetAt = null, bool? IsPlain = null, string? PassedAs = null)
{
    private const string Scheme = "Bearer ";

    /// <summary>The value without the word that stands before a token in a header.</summary>
    public string? Token() => Value?.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase) == true ? Value[Scheme.Length..].Trim() : Value;
}
