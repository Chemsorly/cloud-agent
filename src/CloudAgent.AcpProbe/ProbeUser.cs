using System.Text.Json;
using System.Text.Json.Nodes;
using CloudAgent.Acp;

namespace CloudAgent.AcpProbe;

/// <summary>
/// The person in front of the chat. Allows every permission request that still arrives in yolo mode, and counts them.
/// Picks the second choice of every question.
/// </summary>
internal sealed class ProbeUser : IAcpUser
{
    public int PermissionRequests { get; private set; }

    public List<JsonElement> Questions { get; } = [];

    /// <summary>When set, questions stay open: called once, then never answered.</summary>
    public Action? LeaveOpen { get; set; }

    public Task<string?> ChoosePermissionAsync(JsonElement request, CancellationToken ct)
    {
        PermissionRequests++;
        var options = request.GetProperty("options").EnumerateArray()
            .ToLookup(o => o.GetProperty("kind").GetString(), o => o.GetProperty("optionId").GetString());
        return Task.FromResult(options["allow_always"].Concat(options["allow_once"]).FirstOrDefault());
    }

    public async Task<JsonObject?> AnswerQuestionAsync(JsonElement request, CancellationToken ct)
    {
        Questions.Add(request);
        if (LeaveOpen is { } opened)
        {
            opened();
            await Task.Delay(Timeout.Infinite, ct);
        }

        var form = new JsonObject();
        foreach (var field in request.GetProperty("requestedSchema").GetProperty("properties").EnumerateObject())
        {
            if (Choices(field.Value) is [_, var second, ..])
                form[field.Name] = second;
            else if (field.Value.TryGetProperty("items", out var items) && Choices(items) is [_, var secondItem, ..])
                form[field.Name] = new JsonArray(secondItem);
        }
        return form;
    }

    /// <summary>The values a field offers: a plain <c>enum</c>, or <c>oneOf</c>/<c>anyOf</c> with a <c>const</c> each.</summary>
    public static List<string> Choices(JsonElement field)
    {
        if (field.TryGetProperty("enum", out var values))
            return [.. values.EnumerateArray().Select(v => v.ToString())];
        foreach (var name in new[] { "oneOf", "anyOf" })
            if (field.TryGetProperty(name, out var list))
                return [.. list.EnumerateArray().Where(o => o.TryGetProperty("const", out _)).Select(o => o.GetProperty("const").ToString())];
        return [];
    }
}
