using CloudAgent.Acp;

namespace CloudAgent.AcpProbe;

/// <summary>A tool under test and how it is started. Versions and settings come from the image.</summary>
/// <param name="Model">The model to choose, or null for the one in the settings.</param>
/// <param name="YoloMode">The session mode that means "no prompts", or null when the tool has no such mode.</param>
internal sealed record Tool(string Name, AcpLaunch Launch, string? Model, string? YoloMode)
{
    private static readonly Tool[] All =
    [
        new("claude", new AcpLaunch("claude-agent-acp", []), "haiku", "bypassPermissions"),
        new("opencode", new AcpLaunch("opencode", ["acp"]), null, null)
    ];

    public static IEnumerable<string> Names => All.Select(t => t.Name);

    public static Tool? Find(string name) => All.SingleOrDefault(t => t.Name == name);

    /// <summary>The credentials in our environment, so the recorder can hide them.</summary>
    public static IEnumerable<string> Secrets() =>
        new[] { "CLAUDE_CODE_OAUTH_TOKEN", "COMMANDCODE_API_KEY" }
            .Select(Environment.GetEnvironmentVariable)
            .OfType<string>();
}
