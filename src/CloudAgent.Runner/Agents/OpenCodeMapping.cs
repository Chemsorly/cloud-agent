using System.Text.Json.Nodes;
using CloudAgent.Contracts;

namespace CloudAgent.Runner.Agents;

internal sealed class OpenCodeMapping : AgentMapping
{
    public override IReadOnlyList<string> SecretVariables => ["COMMANDCODE_API_KEY"];

    public override bool? Subscription => false;

    public override bool IsQuestion(string toolName) => toolName == "question";

    /// <summary>The message is only "Questions".</summary>
    public override string QuestionText(JsonNode? request) =>
        request.Find("requestedSchema", "properties") is JsonObject fields
        && fields.Where(f => !f.Key.EndsWith(Questions.Custom)).ToList() is [var only]
        && only.Value.Text("description") is { } text
            ? text
            : base.QuestionText(request);

    protected override ToolState StateOf(JsonObject call) =>
        base.StateOf(call) is var state && state == ToolState.Failed && call.IsTrue("rawOutput", "metadata", "interrupted")
            ? ToolState.Cancelled
            : state;

    protected override ToolKind KindOf(string name, string? kind) =>
        name == "task" ? ToolKind.Subagent : base.KindOf(name, kind);
}
