using System.Text.Json.Nodes;
using CloudAgent.Contracts;

namespace CloudAgent.Runner;

/// <summary>Between the forms of ACP and the questions of the chat, both ways.</summary>
internal static class Questions
{
    /// <summary>A field with this ending takes an own answer for the field with the name before it.</summary>
    public const string Custom = "_custom";

    private const string PermissionField = "option";

    public static Question ToQuestion(string id, string text, JsonNode? request)
    {
        var properties = request.Find("requestedSchema", "properties") as JsonObject ?? [];
        var fields = properties.Where(p => !IsCustom(p.Key, properties)).Select(p =>
        {
            var choices = Choices(p.Value);
            var description = p.Value.Text("description");
            return new AskingField(
                p.Key, p.Value.Text("title") ?? "", choices, p.Value.Text("type") == "array",
                choices.Count == 0 || properties.ContainsKey(p.Key + Custom), description == text ? null : description);
        });
        return new Question(id, text, [.. fields], AskingState.Open, request.Text("toolCallId"));
    }

    public static Permission ToPermission(string id, JsonNode? request) => new(
        id, request.Text("toolCall", "title") ?? "May the agent go on?",
        [
            new AskingField(PermissionField, "",
                [.. request.Items("options").Select(o => new Choice(o.Text("optionId") ?? "", o.Text("name") ?? ""))], false, false)
        ],
        AskingState.Open, request.Text("toolCall", "toolCallId"));

    public static string? ToOption(IReadOnlyList<FieldAnswer>? answers) =>
        answers?.FirstOrDefault(a => a.FieldId == PermissionField)?.Values.FirstOrDefault();

    /// <summary>Null when the question was dismissed.</summary>
    public static JsonObject? ToForm(IReadOnlyList<FieldAnswer>? answers, JsonNode? request)
    {
        if (answers is null)
            return null;
        var properties = request.Find("requestedSchema", "properties") as JsonObject ?? [];
        var form = new JsonObject();
        foreach (var answer in answers.Where(a => properties.ContainsKey(a.FieldId)))
        {
            var type = properties[answer.FieldId].Text("type");
            if (type == "array")
                form[answer.FieldId] = new JsonArray([.. answer.Values.Select(v => (JsonNode)v)]);
            else if (answer.Values is [var value, ..])
                form[answer.FieldId] = ToValue(value, type);

            if (answer.Text is not { Length: > 0 } text)
                continue;
            if (properties.ContainsKey(answer.FieldId + Custom))
                form[answer.FieldId + Custom] = text;
            else
                form[answer.FieldId] = ToValue(text, type);
        }
        return form;
    }

    private static JsonNode ToValue(string text, string? type) => type switch
    {
        "boolean" when bool.TryParse(text, out var yes) => yes,
        "integer" when long.TryParse(text, out var number) => number,
        "number" when double.TryParse(text, out var number) => number,
        _ => text
    };

    private static bool IsCustom(string name, JsonObject properties) =>
        name.EndsWith(Custom) && properties.ContainsKey(name[..^Custom.Length]);

    /// <summary>ACP has several ways to list choices: with a title, plain, and both again inside of <c>items</c>.</summary>
    private static List<Choice> Choices(JsonNode? field)
    {
        if (field.Text("type") == "boolean")
            return [new Choice("true", "Yes"), new Choice("false", "No")];
        var place = field.Text("type") == "array" ? field.Find("items") : field;
        return
        [
            .. place.Items("oneOf").Concat(place.Items("anyOf")).Select(c =>
                new Choice(c.Text("const") ?? "", c.Text("title") ?? c.Text("const") ?? "", c.Text("description"))),
            .. place.Items("enum").Select(c => new Choice(c.Text() ?? "", c.Text() ?? ""))
        ];
    }
}
