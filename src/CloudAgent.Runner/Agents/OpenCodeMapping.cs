using System.Text.Json;
using System.Text.Json.Nodes;
using CloudAgent.Contracts;

namespace CloudAgent.Runner.Agents;

/// <summary>OpenCode, with a configuration of the operator, or with Command Code as the provider.</summary>
internal sealed class OpenCodeMapping : AgentMapping
{
    /// <summary>A login can be a whole configuration, with providers, models and keys. OpenCode reads it itself, and it counts more than our file.</summary>
    private const string Configuration = "OPENCODE_CONFIG_CONTENT";

    private static readonly JsonDocumentOptions AsTolerantAsOpenCode = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };
    private static readonly string[] SecretNames = ["key", "token", "secret", "password", "authorization", "headers"];

    private static string Folder(string home) => Path.Combine(home, ".config", "opencode");

    public override void WriteSettings(string home, IReadOnlyList<Variable> login)
    {
        var settings = new JsonObject
        {
            ["$schema"] = "https://opencode.ai/config.json",
            ["update"] = "disable",
            ["share"] = "disabled",
            // For undoing changes, which there is no button for. They would fill the drive.
            ["snapshots"] = false,
            ["instructions"] = new JsonArray(Rules(home, "machine"), Rules(home, "instructions")),
            // No permission prompts: the pod is the protection.
            ["permissions"] = new JsonArray(new JsonObject { ["action"] = "*", ["resource"] = "*", ["effect"] = "allow" })
        };
        if (login.FirstOrDefault(v => v.Name == Configuration) is not { Value: { } configuration })
            AddCommandCode(settings);
        else if (Read(configuration) is { } own)
            AddHiddenAgents(settings, own.Text("model"), own.Text("small_model"));
        else
            // OpenCode would leave it out without a word, and go on with a free model of its own.
            settings["policies"] = new JsonArray(Use("*", "deny"));
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Folder(home)).FullName, "opencode.json"), settings.ToJsonString());
    }

    /// <summary>In a configuration, everything that is named like a secret.</summary>
    public override IEnumerable<string> SecretsIn(Variable login)
    {
        return login is { Name: Configuration, Value: { } value } ? Of(Read(value), isSecret: false) : [];

        static IEnumerable<string> Of(JsonNode? node, bool isSecret) => node switch
        {
            JsonObject o => o.SelectMany(p =>
                Of(p.Value, isSecret || SecretNames.Any(n => p.Key.Contains(n, StringComparison.OrdinalIgnoreCase)))),
            JsonArray a => a.SelectMany(i => Of(i, isSecret)),
            JsonValue v when isSecret && v.TryGetValue<string>(out var text) => [text, new Variable("", text).Token()!],
            _ => []
        };
    }

    private static JsonObject? Read(string configuration)
    {
        try
        {
            return JsonNode.Parse(configuration, documentOptions: AsTolerantAsOpenCode) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Without a model for them, OpenCode takes one of its own choice, for example to name a session.</summary>
    private static void AddHiddenAgents(JsonObject settings, string? model, string? small = null)
    {
        if (model is null)
            return;
        settings["agents"] = new JsonObject
        {
            ["title"] = new JsonObject { ["model"] = small ?? model },
            ["summary"] = new JsonObject { ["model"] = model },
            ["compaction"] = new JsonObject { ["model"] = model }
        };
    }

    private static void AddCommandCode(JsonObject settings)
    {
        // Not "commandcode", the name OpenCode knows: that one brings all models of the provider along, and some of them cost a lot.
        const string provider = "command-code";
        const string id = "deepseek/deepseek-v4.1-flash";
        const string model = $"{provider}/{id}";
        settings["policies"] = new JsonArray(Use("*", "deny"), Use(provider, "allow"));
        settings["model"] = model;
        AddHiddenAgents(settings, model);
        settings["providers"] = new JsonObject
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
        };

        static JsonObject Effort(string level) =>
            new() { ["id"] = level, ["body"] = new JsonObject { ["reasoning_effort"] = level } };
    }

    private static JsonObject Use(string provider, string effect) =>
        new() { ["action"] = "provider.use", ["resource"] = provider, ["effect"] = effect };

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
