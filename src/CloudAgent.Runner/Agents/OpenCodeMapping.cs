using System.Text.Json;
using System.Text.Json.Nodes;
using CloudAgent.Contracts;

namespace CloudAgent.Runner.Agents;

/// <summary>OpenCode, with a configuration of the operator, or with Command Code as the provider.</summary>
/// <param name="catalog">All models OpenCode knows, as a file from models.dev. It is in the image.</param>
internal sealed class OpenCodeMapping(string catalog = "/opt/opencode/models.json") : AgentMapping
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
        JsonObject? own = null;
        if (login.FirstOrDefault(v => v.Name == Configuration) is not { Value: { } configuration })
            AddCommandCode(settings);
        else if ((own = Read(configuration)) is not null)
            AddHiddenAgents(settings, own.Text("model"), own.Text("small_model"));
        else
            // OpenCode would leave it out without a word, and go on with a free model of its own.
            settings["policies"] = new JsonArray(Use("*", "deny"));
        var folder = Directory.CreateDirectory(Folder(home)).FullName;
        File.WriteAllText(Path.Combine(folder, "opencode.json"), settings.ToJsonString());
        // The image names this file in OPENCODE_MODELS_PATH. Without it, OpenCode goes back to everything it knows, so it is always written.
        File.WriteAllText(Path.Combine(folder, "models.json"), OnlyConfigured(own).ToJsonString());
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

    /// <summary>
    /// Of the models that OpenCode knows, only those the configuration names. Otherwise everything the providers have can be chosen, in the
    /// app and by the agent for its subagents, and some of it costs a lot.
    /// </summary>
    private JsonObject OnlyConfigured(JsonObject? configuration)
    {
        var result = new JsonObject();
        if (configuration is null || !File.Exists(catalog))
            return result;
        var named = Named(configuration, null).ToHashSet();
        foreach (var (provider, known) in JsonNode.Parse(File.ReadAllText(catalog))!.AsObject())
        {
            if (known is not JsonObject || known["models"] is not JsonObject models || models.All(m => !named.Contains((provider, m.Key))))
                continue;
            var copy = known.DeepClone().AsObject();
            copy["models"] = new JsonObject(models.Where(m => named.Contains((provider, m.Key))).Select(m => KeyValuePair.Create(m.Key, m.Value?.DeepClone())));
            result[provider] = copy;
        }
        return result;
    }

    /// <summary>Provider and id of every model in a configuration: below its provider, and as "provider/id" wherever a model is chosen.</summary>
    private static IEnumerable<(string Provider, string Id)> Named(JsonObject node, string? name)
    {
        if (name is "provider" or "providers")
            foreach (var (provider, settings) in node)
                foreach (var (id, model) in settings.Find("models") as JsonObject ?? [])
                {
                    yield return (provider, id);
                    // The name can be one of its own, for a model with another id.
                    if ((model.Text("modelID") ?? model.Text("id")) is { } real)
                        yield return (provider, real);
                }
        foreach (var (key, value) in node)
            if (value is JsonObject child)
                foreach (var found in Named(child, key))
                    yield return found;
            else if (key is "model" or "small_model" && node.Text(key)?.Split('/', 2) is [var provider, var id])
                yield return (provider, id.Split('#')[0]);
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
