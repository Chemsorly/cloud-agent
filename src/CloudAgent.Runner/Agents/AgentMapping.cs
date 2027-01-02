using System.Text.Json.Nodes;
using CloudAgent.Contracts;

namespace CloudAgent.Runner.Agents;

/// <summary>
/// How messages of an agent become entries of the chat log. This class knows ACP as it is written down; an agent that does
/// something in its own way has a class of its own.
/// </summary>
internal class AgentMapping
{
    public static AgentMapping For(string agent) => agent switch
    {
        "claude" => new ClaudeMapping(),
        "opencode" => new OpenCodeMapping(),
        _ => new AgentMapping()
    };

    /// <summary>Writes the agent's settings before it starts. They are ours, so they are written every time.</summary>
    /// <param name="login">What the agent gets as variables.</param>
    public virtual void WriteSettings(string home, IReadOnlyList<Variable> login) { }

    /// <summary>Secrets inside of a login that is more than one value. They are hidden in the chat like the login itself.</summary>
    public virtual IEnumerable<string> SecretsIn(Variable login) => [];

    /// <summary>Texts the agent reads before everything else, in every session. They stay out of the workspace.</summary>
    /// <param name="environment">Where the agent is.</param>
    /// <param name="instructions">What the person has written, may be empty.</param>
    public virtual void WriteRules(string home, string environment, string instructions) { }

    /// <summary>What a new or loaded session has to say, in the way of this agent, so the text is added to its system prompt.</summary>
    /// <returns>For <c>_meta</c>. Null when the agent has no way for it.</returns>
    public virtual JsonObject? AddToSystemPrompt(string text) => null;

    /// <summary>The message a subagent belongs to, or null.</summary>
    public virtual string? ParentOf(JsonNode? update) => null;

    /// <summary>These calls come as a question too, and one of the two is enough.</summary>
    public virtual bool IsQuestion(string toolName) => false;

    /// <summary>The text of a question. Forms with a single field sometimes have it there.</summary>
    public virtual string QuestionText(JsonNode? request) => request.Text("message") ?? "";

    /// <param name="call">
    /// All fields the agent has sent for this call so far. A field that is missing in a later message keeps its value.
    /// </param>
    public ToolCall ToToolCall(string id, JsonObject call)
    {
        var name = NameOf(call);
        var state = StateOf(call);
        var (output, cut) = state == ToolState.Running ? (null, false) : Limits.Shorten(OutputOf(call, state) ?? "");
        var lines = call.Items("locations").Select(l => (int?)l.Number("line")).ToList();
        var diffs = call.Items("content").Where(c => c.Text("type") == "diff")
            .Select((d, i) => Limits.Shorten(new FileDiff(
                d.Text("path") ?? "", d.Text("oldText"), d.Text("newText") ?? "", lines.ElementAtOrDefault(i)))).ToList();
        return new ToolCall(
            id, KindOf(name, call.Text("kind")), name, call.Text("title") ?? name, state, Limits.Shorten(call.Find("rawInput")),
            string.IsNullOrEmpty(output) ? null : output, cut ? true : null, diffs is [] ? null : diffs, ParentOf(call));
    }

    protected virtual string NameOf(JsonObject call) => call.Text("name") ?? call.Text("kind") ?? "";

    /// <summary>Not every agent says "in progress", so everything before the end counts as running.</summary>
    protected virtual ToolState StateOf(JsonObject call) => call.Text("status") switch
    {
        "completed" => ToolState.Done,
        "failed" => ToolState.Failed,
        _ => ToolState.Running
    };

    protected virtual ToolKind KindOf(string name, string? kind) => kind switch
    {
        "read" => ToolKind.Read,
        "search" => ToolKind.Search,
        "edit" or "delete" or "move" => ToolKind.Change,
        "execute" => ToolKind.Command,
        "fetch" => ToolKind.Web,
        _ => ToolKind.Other
    };

    protected virtual string? OutputOf(JsonObject call, ToolState state)
    {
        var texts = call.Items("content").Where(c => c.Text("type") == "content").Select(c => c.Text("content", "text")).OfType<string>();
        var text = string.Join("\n", texts);
        return text.Length > 0 ? text : call.Text("rawOutput");
    }

    /// <summary>Media type and base64 text of every picture in the result of a call.</summary>
    public IEnumerable<(string MediaType, string Data)> PicturesOf(JsonObject call)
    {
        foreach (var item in call.Items("content"))
        {
            if (item.Text("type") != "content" || item.Text("content", "type") != "image")
                continue;
            var mediaType = item.Text("content", "mimeType");
            var data = item.Text("content", "data");
            if (mediaType is not null && data is not null)
                yield return (mediaType, data);
        }
    }
}
