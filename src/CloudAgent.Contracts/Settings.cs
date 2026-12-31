using System.Text.RegularExpressions;

namespace CloudAgent.Contracts;

/// <summary>What all sessions of one person get. Counts from the next start of a pod.</summary>
/// <param name="Instructions">Markdown, read by every agent first.</param>
/// <param name="Variables">Environment variables, for example a token.</param>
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
        foreach (var server in Servers)
        {
            if (!ServerName().IsMatch(server.Name))
                return $"\"{server.Name}\" can't be the name of a server. Use letters, digits, - and _.";
            if (string.IsNullOrWhiteSpace(server.Target))
                return $"The server {server.Name} needs {(server.Transport == McpTransport.Stdio ? "a command" : "an address")}.";
            if (server.Transport != McpTransport.Stdio
                && !(Uri.TryCreate(server.Target, UriKind.Absolute, out var address) && address.Scheme is "http" or "https"))
                return $"The address of {server.Name} has to begin with https:// or http://.";
            foreach (var value in server.Values ?? [])
                if (!(server.Transport == McpTransport.Stdio ? VariableName() : HeaderName()).IsMatch(value.Name))
                    return $"\"{value.Name}\" is not a possible name.";
        }
        if (Variables.FirstOrDefault(v => !VariableName().IsMatch(v.Name)) is { } wrong)
            return $"\"{wrong.Name}\" can't be the name of a variable. Use letters, digits and _.";
        if (Variables.FirstOrDefault(v => v.Name is "HOME" or "PATH") is { } ours)
            return $"{ours.Name} belongs to the session and can't be changed.";
        return Twice(Servers.Select(s => s.Name)) ?? Twice(Variables.Select(v => v.Name))
            ?? Servers.Select(s => Twice((s.Values ?? []).Select(v => v.Name))).FirstOrDefault(p => p is not null);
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
public sealed record McpServer(string Name, McpTransport Transport, string Target, IReadOnlyList<Variable>? Values = null);

public enum McpTransport { Unknown, Stdio, Http, Sse }

/// <param name="Value">
/// A browser never gets it. From a browser, null means: as it is stored. The runner gets all values.
/// </param>
public sealed record Variable(string Name, string? Value = null, DateTimeOffset? SetAt = null);
