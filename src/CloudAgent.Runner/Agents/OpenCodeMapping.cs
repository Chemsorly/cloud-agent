using System.Text.Json.Nodes;
using CloudAgent.Contracts;

namespace CloudAgent.Runner.Agents;

/// <summary>OpenCode with Command Code as the provider.</summary>
internal sealed class OpenCodeMapping : AgentMapping
{
    private static string Folder(string home) => Path.Combine(home, ".config", "opencode");

    public override void WriteSettings(string home)
    {
        // Not "commandcode", the name OpenCode knows: that one brings all models of the provider along, and some of them cost a lot.
        // OpenCode names its sessions with a model of its own choice, unless the hidden agents have one.
        const string provider = "command-code";
        const string id = "deepseek/deepseek-v4.1-flash";
        const string model = $"{provider}/{id}";
        var folder = Directory.CreateDirectory(Folder(home)).FullName;
        File.WriteAllText(Path.Combine(folder, "opencode.json"), new JsonObject
        {
            ["$schema"] = "https://opencode.ai/config.json",
            ["update"] = "disable",
            ["share"] = "disabled",
            // For undoing changes, which there is no button for. They would fill the drive.
            ["snapshots"] = false,
            ["instructions"] = new JsonArray(Rules(home, "machine"), Rules(home, "instructions")),
            // No permission prompts: the pod is the protection.
            ["permissions"] = new JsonArray(new JsonObject { ["action"] = "*", ["resource"] = "*", ["effect"] = "allow" }),
            ["policies"] = new JsonArray(Use("*", "deny"), Use(provider, "allow")),
            ["model"] = model,
            ["agents"] = new JsonObject
            {
                ["title"] = new JsonObject { ["model"] = model },
                ["summary"] = new JsonObject { ["model"] = model },
                ["compaction"] = new JsonObject { ["model"] = model }
            },
            ["providers"] = new JsonObject
            {
                [provider] = new JsonObject
                {
                    ["name"] = "Command Code",
                    ["env"] = new JsonArray("COMMANDCODE_API_KEY"),
                    ["package"] = "@opencode/ai/providers/openai-compatible",
                    ["settings"] = new JsonObject { ["baseURL"] = "https://api.commandcode.ai/provider/v1" },
                    ["models"] = new JsonObject
                    {
                        [id] = new JsonObject
                        {
                            ["name"] = "DeepSeek V4.1 Flash",
                            ["capabilities"] = new JsonObject
                            {
                                ["tools"] = true, ["input"] = new JsonArray("text", "image"), ["output"] = new JsonArray("text")
                            },
                            ["limit"] = new JsonObject { ["context"] = 1_000_000, ["output"] = 384_000 },
                            ["variants"] = new JsonArray(Effort("low"), Effort("high"), Effort("max"))
                        }
                    }
                }
            }
        }.ToJsonString());

        static JsonObject Use(string provider, string effect) =>
            new() { ["action"] = "provider.use", ["resource"] = provider, ["effect"] = effect };

        static JsonObject Effort(string level) =>
            new() { ["id"] = level, ["body"] = new JsonObject { ["reasoning_effort"] = level } };
    }

    public override void WriteRules(string home, string environment, string instructions)
    {
        Directory.CreateDirectory(Folder(home));
        File.WriteAllText(Rules(home, "machine"), environment);
        File.WriteAllText(Rules(home, "instructions"), instructions);
    }

    private static string Rules(string home, string name) => Path.Combine(Folder(home), $"cloud-agent-{name}.md");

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
        name is "task" or "subagent" ? ToolKind.Subagent : base.KindOf(name, kind);
}
