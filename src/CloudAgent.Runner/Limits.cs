using System.Text.Json;
using System.Text.Json.Nodes;
using CloudAgent.Contracts;

namespace CloudAgent.Runner;

/// <summary>Keeps entries of the chat log at a size a phone can load.</summary>
internal static class Limits
{
    public const int Text = 100_000;
    private const int InputText = 10_000;
    private const int Context = 3;

    /// <summary>Beginning and end of a long text. The end of a command's output is what matters most, of a file the beginning.</summary>
    public static (string Text, bool Cut) Shorten(string text, int limit = Text)
    {
        if (text.Length <= limit)
            return (text, false);
        var half = limit / 2;
        // Never in the middle of a character of two halves.
        var start = char.IsHighSurrogate(text[half - 1]) ? half - 1 : half;
        var end = char.IsLowSurrogate(text[^half]) ? half - 1 : half;
        return ($"{text[..start]}\n\n[… {text.Length - start - end:N0} characters left out …]\n\n{text[^end..]}", true);
    }

    /// <summary>The input of a tool call. A long one, such as the content of a new file, gets its longest texts cut.</summary>
    public static JsonElement? Shorten(JsonNode? input)
    {
        if (input is null)
            return null;
        var json = input.ToJsonString();
        if (json.Length > Text)
        {
            var copy = JsonNode.Parse(json)!;
            Cut(copy);
            json = copy.ToJsonString();
            if (json.Length > Text)
                return null;
        }
        return JsonDocument.Parse(json).RootElement;

        static void Cut(JsonNode node)
        {
            var children = node is JsonObject o ? o.Select(p => p.Value).ToList() : node is JsonArray a ? [.. a] : [];
            foreach (var child in children)
                if (child is JsonValue value && value.TryGetValue<string>(out var text) && text.Length > InputText)
                    value.ReplaceWith(Shorten(text, InputText).Text);
                else if (child is not null)
                    Cut(child);
        }
    }

    /// <summary>Some agents send the whole file before and after. Only the changed part with a few lines around it is kept.</summary>
    public static FileDiff Shorten(FileDiff diff)
    {
        if (diff.OldText is { } old && old.Length + diff.NewText.Length > InputText)
        {
            var (a, b) = (old.Split('\n'), diff.NewText.Split('\n'));
            var most = Math.Min(a.Length, b.Length);
            var head = 0;
            while (head < most && a[head] == b[head])
                head++;
            var tail = 0;
            while (tail < most - head && a[^(tail + 1)] == b[^(tail + 1)])
                tail++;
            head = Math.Max(0, head - Context);
            tail = Math.Max(0, tail - Context);
            diff = diff with
            {
                OldText = string.Join('\n', a[head..^tail]), NewText = string.Join('\n', b[head..^tail]),
                Line = (diff.Line ?? 1) + head
            };
        }
        var (oldText, oldCut) = Shorten(diff.OldText ?? "");
        var (newText, newCut) = Shorten(diff.NewText);
        return oldCut || newCut ? diff with { OldText = diff.OldText is null ? null : oldText, NewText = newText, Cut = true } : diff;
    }
}
