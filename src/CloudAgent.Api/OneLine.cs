using System.Text.RegularExpressions;
using CloudAgent.Contracts;

namespace CloudAgent.Api;

/// <summary>What a list can show about an entry.</summary>
internal static partial class OneLine
{
    private const int Most = 140;

    /// <returns>Null for an entry that says nothing.</returns>
    public static string? Of(EventData? data) => data switch
    {
        TurnStarted started => Of(started.Prompt.Text),
        AgentText text => Of(text.Text),
        ToolCall { State: ToolState.Running, ParentId: null } call => Of(call.Title),
        Asking { State: AskingState.Open } asking => Of(asking.Text),
        _ => null
    };

    /// <summary>The first line with words in it, without Markdown.</summary>
    public static string? Of(string text)
    {
        var line = text.Split('\n').Select(l => Marks().Replace(Links().Replace(l, "$1"), "").Trim())
            .FirstOrDefault(l => l.Any(char.IsLetterOrDigit));
        return line is null || line.Length <= Most ? line : line[..(char.IsHighSurrogate(line[Most - 1]) ? Most - 1 : Most)] + "…";
    }

    [GeneratedRegex(@"!?\[([^\]]*)\]\([^)]*\)")]
    private static partial Regex Links();

    /// <summary>Not the underscore, it is part of many names.</summary>
    [GeneratedRegex(@"^\s*(#+|>|[-*+]|\d+\.)\s+|[*`|]|~~")]
    private static partial Regex Marks();
}
