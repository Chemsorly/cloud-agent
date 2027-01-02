using System.Text;
using CloudAgent.Contracts;

namespace CloudAgent.Chat;

/// <summary>A chat as Markdown: prompts and answers in full, each step as one line without its output.</summary>
public static class ChatExport
{
    public static string ToMarkdown(string name, IReadOnlyList<ChatTurn> turns)
    {
        var text = new StringBuilder($"# {name}\n");
        foreach (var turn in turns)
        {
            if (turn.Prompt is { Data: TurnStarted { Prompt: var prompt } } start)
            {
                text.Append($"\n## You, {start.Since.ToLocalTime():yyyy-MM-dd HH:mm}\n\n{prompt.Text}\n");
                foreach (var file in prompt.Files ?? [])
                    text.Append($"\n- Attached: {file.Name}\n");
                text.Append("\n## Agent\n");
            }
            AddParts(text, turn.Work.Concat(turn.Parts));
            if (turn.End is { Data: TurnEnded { Reason: not TurnEnd.Done } end } && !turn.HasOnlyWaited)
                text.Append($"\n*{Words.Of(end).Title}*\n");
        }
        return text.ToString();
    }

    /// <summary>Only what the agent has written.</summary>
    public static string AnswerOf(ChatTurn turn) => string.Join("\n\n", turn.Work.Concat(turn.Parts)
        .OfType<TextPart>().Select(p => p.Item.Data).OfType<AgentText>().Select(t => t.Text.Trim())) + "\n";

    private static void AddParts(StringBuilder text, IEnumerable<TurnPart> parts)
    {
        var wasStep = false;
        foreach (var part in parts)
        {
            // One list for steps in a row.
            if (!wasStep || part is not StepsPart)
                text.Append('\n');
            wasStep = part is StepsPart;
            switch (part)
            {
                case TextPart { Item.Data: AgentText said }:
                    text.Append($"{said.Text.Trim()}\n");
                    break;
                case AskingPart { Item.Data: Asking asking }:
                    text.Append($"**{asking.Text.Trim()}**\n\n{Words.Of(asking)}\n");
                    break;
                case StepsPart steps:
                    AddSteps(text, steps.Steps, "");
                    break;
            }
        }
    }

    private static void AddSteps(StringBuilder text, IReadOnlyList<ChatStep> steps, string indent)
    {
        foreach (var step in steps)
        {
            if (step.Item.Data is not ToolCall call)
                continue;
            var (_, verb, subject) = Words.Of(call);
            // The subject is often a command, and that may have several lines.
            var what = subject is null ? "" : $" `{subject.ReplaceLineEndings(" ").Replace('`', '\'')}`";
            var state = Words.Of(call.State) is { } said ? $" ({said.ToLowerInvariant()})" : "";
            text.Append($"{indent}- {verb.ReplaceLineEndings(" ")}{what}{state}\n");
            AddSteps(text, step.Steps, $"{indent}  ");
        }
    }
}
