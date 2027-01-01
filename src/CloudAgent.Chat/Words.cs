using System.Globalization;
using CloudAgent.Contracts;

namespace CloudAgent.Chat;

/// <summary>How things are said in the chat.</summary>
public static class Words
{
    public static string Of(TimeSpan duration) => duration switch
    {
        { TotalSeconds: < 1 } => "",
        { TotalMinutes: < 1 } => $"{duration.Seconds} s",
        { TotalHours: < 1 } => $"{duration.Minutes}:{duration.Seconds:00}",
        _ => $"{(int)duration.TotalHours} h {duration.Minutes:00} min"
    };

    /// <summary>For example "62 steps: 14 web searches, 3 subagents, 9 changed files".</summary>
    public static string Of(IReadOnlyList<TurnPart> work)
    {
        var steps = work.OfType<StepsPart>().SelectMany(p => p.Steps).Select(s => s.Item.Data).ToList();
        var calls = steps.OfType<ToolCall>().ToList();
        int Count(ToolKind kind) => calls.Count(c => c.Kind == kind);
        var files = calls.Where(c => c.Kind == ToolKind.Change)
            .SelectMany(c => c.Diffs is { Count: > 0 } diffs ? diffs.Select(d => d.Path) : [c.Title]).Distinct().Count();
        string[] parts =
        [
            .. new[]
            {
                Some(files, "changed file"), Some(Count(ToolKind.Command), "command"), Some(Count(ToolKind.Subagent), "subagent"),
                Some(Count(ToolKind.Web), "web search", "web searches"), Some(Count(ToolKind.Read), "file read", "files read"),
                Some(Count(ToolKind.Search), "search", "searches"), Some(Count(ToolKind.Mcp), "MCP call")
            }.OfType<string>()
        ];
        return $"{Some(steps.Count, "step")}{(parts.Length > 0 ? ": " : "")}{string.Join(", ", parts)}";
    }

    public static (string Icon, string Verb, string? Subject) Of(ToolCall call)
    {
        var isRunning = call.State == ToolState.Running;
        return call.Kind switch
        {
            ToolKind.Command => ("terminal", isRunning ? "Running" : "Ran", call.Title),
            ToolKind.Change when call.Diffs is { Count: > 0 } diffs => (
                "pen", isRunning ? "Changing" : diffs.All(d => d.OldText is null) ? "Wrote" : "Changed",
                diffs.Select(d => d.Path).Distinct().Count() is > 1 and var many ? $"{many} files" : FileOf(diffs[0].Path)),
            ToolKind.Change => ("pen", call.Title, null),
            ToolKind.Read => ("file", call.Title, null),
            ToolKind.Search => ("search", call.Title, null),
            ToolKind.Web => ("web", call.Title, null),
            ToolKind.Subagent => ("people", "Subagent:", call.Title),
            _ => ("tool", call.Title, call.Title == call.Name ? null : call.Name)
        };
    }

    /// <summary>The answer of a question that is closed.</summary>
    public static string Of(Asking asking) => asking.State == AskingState.Answered
        ? string.Join("; ", (asking.Answers ?? []).Select(a =>
        {
            var choices = asking.Fields.FirstOrDefault(f => f.Id == a.FieldId)?.Choices ?? [];
            return string.Join(", ", a.Values.Select(v => choices.FirstOrDefault(c => c.Value == v)?.Label ?? v)
                .Append(a.Text).Where(t => !string.IsNullOrWhiteSpace(t)));
        }))
        : "Not answered";

    /// <summary>For everything but a normal end.</summary>
    public static (string? Kind, string Title, string? Text) Of(TurnEnded end) => end.Reason switch
    {
        TurnEnd.Cancelled => (null, "Stopped", null),
        TurnEnd.Interrupted => ("warn", "Interrupted", "The machine of this session went away in the middle of the work. Its files are still there."),
        TurnEnd.OutOfMemory => ("bad", "Interrupted: out of memory", "A program needed more memory than this session has. Its files are still there."),
        TurnEnd.LimitReached => ("warn", "The limit of this subscription is used up", end.Detail),
        TurnEnd.LoginExpired => ("bad", "The agent is not logged in any more", end.Detail ?? "Its login has to be renewed. The session goes on after that."),
        _ => ("bad", "The agent reported an error", end.Detail)
    };

    public static string? Of(ToolState state) => state switch
    {
        ToolState.Failed => "Failed",
        ToolState.Cancelled => "Stopped",
        ToolState.Interrupted => "Interrupted",
        _ => null
    };

    /// <summary>For example "42 %" or "<1 %".</summary>
    public static string Percent(double percent) =>
        percent <= 0 ? "0 %" : percent < 1 ? "<1 %" : $"{percent.ToString("0", CultureInfo.InvariantCulture)} %";

    /// <summary>For example "21k" or "1M".</summary>
    public static string Tokens(long tokens)
    {
        var value = Math.Max(0, tokens);
        return value < 1_000 ? value.ToString(CultureInfo.InvariantCulture)
            : value < 1_000_000 ? $"{(value / 1_000.0).ToString("0.#", CultureInfo.InvariantCulture)}k"
            : $"{(value / 1_000_000.0).ToString("0.#", CultureInfo.InvariantCulture)}M";
    }

    /// <summary>A cost with its currency, the same on every device.</summary>
    public static string Money(Cost cost)
    {
        var amount = cost.Amount.ToString(cost.Amount >= 1 ? "0.00" : "0.####", CultureInfo.InvariantCulture);
        return (cost.Currency ?? "").Trim().ToUpperInvariant() switch
        {
            "USD" => $"${amount}",
            "EUR" => $"€{amount}",
            "" => amount,
            var currency => $"{amount} {currency}"
        };
    }

    private static string FileOf(string path) => path[(path.LastIndexOfAny(['/', '\\']) + 1)..];

    private static string? Some(int count, string one, string? many = null) =>
        count == 0 ? null : count == 1 ? $"1 {one}" : $"{count} {many ?? one + "s"}";
}
