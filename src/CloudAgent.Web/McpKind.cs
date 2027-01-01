using CloudAgent.Contracts;

namespace CloudAgent.Web;

/// <summary>How a server is started or reached, as people think of it. A kind with a command spares them from typing it.</summary>
/// <param name="Label">Of the field for the package, the command or the address.</param>
/// <param name="Command">What stands before the text of that field.</param>
internal sealed record McpKind(string Title, McpTransport Transport, string Label, string Example, string Command = "")
{
    public static IReadOnlyList<McpKind> All { get; } =
    [
        new("uvx (Python package)", McpTransport.Stdio, "Package and its arguments", "mcp-grafana -disable-write", "uvx"),
        // Without -y it would ask whether it may install the package, and nobody answers.
        new("npx (Node package)", McpTransport.Stdio, "Package and its arguments", "@upstash/context7-mcp", "npx -y"),
        new("Other command", McpTransport.Stdio, "Command", "node /drive/workspace/server.js"),
        new("HTTP", McpTransport.Http, "Address", "https://example.com/mcp"),
        new("SSE (older servers)", McpTransport.Sse, "Address", "https://example.com/sse")
    ];

    public static McpKind Of(McpServer server) => All.First(k => k.Transport == server.Transport && k.Fits(server.Target));

    /// <summary>The target without the command.</summary>
    public string Shorten(string target)
    {
        var rest = target.Trim();
        foreach (var word in Command.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            if (rest.StartsWith($"{word} ", StringComparison.Ordinal))
                rest = rest[word.Length..].TrimStart();
        return rest;
    }

    /// <summary>The target with the command, also when somebody has pasted it with the package.</summary>
    public string Complete(string text) => $"{Command} {Shorten(text)}".Trim();

    private bool Fits(string target) => Command.Length == 0 || target.StartsWith($"{Command.Split(' ')[0]} ", StringComparison.Ordinal);
}
