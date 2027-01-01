using System.Text.Json.Nodes;
using CloudAgent.Contracts;

namespace CloudAgent.Runner.Agents;

/// <summary>Claude Code through <c>claude-agent-acp</c>.</summary>
internal sealed class ClaudeMapping : AgentMapping
{
    public override IReadOnlyList<string> SecretVariables => ["CLAUDE_CODE_OAUTH_TOKEN", "ANTHROPIC_API_KEY"];

    public override bool? Subscription
    {
        get
        {
            var oauth = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CLAUDE_CODE_OAUTH_TOKEN"));
            var key = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY"));
            return oauth == key ? null : oauth;
        }
    }

    public override void WriteSettings(string home)
    {
        var folder = Directory.CreateDirectory(Path.Combine(home, ".claude"));
        // No permission prompts: the pod is the protection. Transcripts are what a session continues from, so they stay.
        File.WriteAllText(Path.Combine(folder.FullName, "settings.json"), """
            {
              "permissions": { "defaultMode": "bypassPermissions" },
              "cleanupPeriodDays": 3650
            }
            """);
    }

    public override void WriteRules(string home, string environment, string instructions)
    {
        var folder = Directory.CreateDirectory(Path.Combine(home, ".claude", "rules")).FullName;
        File.WriteAllText(Path.Combine(folder, "cloud-agent-machine.md"), environment);
        File.WriteAllText(Path.Combine(folder, "cloud-agent-instructions.md"), instructions);
    }

    public override JsonObject AddToSystemPrompt(string text) => new() { ["systemPrompt"] = new JsonObject { ["append"] = text } };

    public override string? ParentOf(JsonNode? update) => update.Text("_meta", "claudeCode", "parentToolUseId");

    public override bool IsQuestion(string toolName) => toolName == "AskUserQuestion";

    protected override string NameOf(JsonObject call) => call.Text("_meta", "claudeCode", "toolName") ?? base.NameOf(call);

    /// <summary>A stopped call arrives as failed, with a text that is meant for the model.</summary>
    protected override ToolState StateOf(JsonObject call) =>
        base.StateOf(call) is var state && state == ToolState.Failed
        && call.Text("_meta", "claudeCode", "nonExecutionKind") == "user-rejected"
            ? ToolState.Cancelled
            : state;

    protected override ToolKind KindOf(string name, string? kind) =>
        name.StartsWith("mcp__") ? ToolKind.Mcp
        : name is "Task" or "Agent" ? ToolKind.Subagent
        : name is "WebSearch" or "WebFetch" ? ToolKind.Web
        : base.KindOf(name, kind);

    protected override string? OutputOf(JsonObject call, ToolState state)
    {
        if (state == ToolState.Cancelled)
            return null;
        // The diff says it all; the text next to it is meant for the model.
        if (state == ToolState.Done && call.Items("content").Any(c => c.Text("type") == "diff"))
            return null;
        return base.OutputOf(call, state) is { } text ? Unwrap(text) : null;
    }

    /// <summary>The output of a command comes as a Markdown code block.</summary>
    private static string Unwrap(string text)
    {
        var firstLine = text.IndexOf('\n');
        if (!text.StartsWith("```") || firstLine < 0)
            return text;
        var fence = text[..text.TakeWhile(c => c == '`').Count()];
        return text.Length > firstLine + fence.Length && text.EndsWith($"\n{fence}")
            ? text[(firstLine + 1)..^(fence.Length + 1)]
            : text;
    }
}
