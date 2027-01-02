using System.Text.Json;
using System.Text.Json.Serialization;

namespace CloudAgent.Contracts;

/// <summary>The data of an <see cref="Entry"/>, the same for every agent.</summary>
public abstract record EventData
{
    private static readonly Dictionary<string, Type> Types = new()
    {
        ["turn.started"] = typeof(TurnStarted),
        ["turn.ended"] = typeof(TurnEnded),
        ["text"] = typeof(AgentText),
        ["thought"] = typeof(AgentThought),
        ["tool"] = typeof(ToolCall),
        ["question"] = typeof(Question),
        ["permission"] = typeof(Permission),
        ["session"] = typeof(SessionChanged),
        ["usage"] = typeof(Usage),
        ["tasks"] = typeof(TaskList),
        ["account"] = typeof(Account),
        ["drive"] = typeof(DriveUsed),
        ["other"] = typeof(OtherMessage)
    };
    private static readonly Dictionary<Type, string> TypeNames = Types.ToDictionary(t => t.Value, t => t.Key);

    /// <summary>Goes into <see cref="Entry.Type"/>.</summary>
    [JsonIgnore]
    public string Type => TypeNames[GetType()];

    /// <summary>Goes into <see cref="Entry.Data"/>.</summary>
    public JsonElement ToJson() => JsonSerializer.SerializeToElement(this, GetType(), ContractJson.Options);

    internal static EventData? Read(string type, JsonElement data) =>
        Types.TryGetValue(type, out var known) ? (EventData?)data.Deserialize(known, ContractJson.Options) : null;
}

/// <summary>The runner took a prompt. Reported before the agent gets it, so no prompt ever runs twice.</summary>
public sealed record TurnStarted(Prompt Prompt) : EventData;

/// <param name="Detail">What the agent said about it, for example the text of an error.</param>
public sealed record TurnEnded(TurnEnd Reason, string? Detail = null) : EventData;

public enum TurnEnd { Unknown, Done, Cancelled, Interrupted, Failed, LimitReached, LoginExpired, OutOfMemory }

/// <param name="Text">The whole message so far, as Markdown.</param>
public sealed record AgentText(string Id, string Text, IReadOnlyList<Picture>? Pictures = null) : EventData;

/// <param name="Text">The whole thought so far, as Markdown.</param>
public sealed record AgentThought(string Id, string Text) : EventData;

/// <summary>Always the whole current state, never a change. The one with the same <paramref name="Id"/> is replaced.</summary>
/// <param name="Name">The agent's own name for the tool.</param>
/// <param name="Input">As the agent sent it; its fields depend on the tool.</param>
/// <param name="OutputCut">The output was longer than what is kept.</param>
/// <param name="ParentId">The call of the subagent this one belongs to.</param>
public sealed record ToolCall(
    string Id, ToolKind Kind, string Name, string Title, ToolState State, JsonElement? Input = null, string? Output = null,
    bool? OutputCut = null, IReadOnlyList<FileDiff>? Diffs = null, string? ParentId = null,
    IReadOnlyList<Picture>? Pictures = null) : EventData;

/// <summary>A picture the agent shows. Its content is stored like an attached file.</summary>
/// <param name="Source">The address in the Markdown of a text, exactly as it is there. Null for a picture from a tool.</param>
public sealed record Picture(Guid File, string? Source = null)
{
    public const long MostBytes = 10 * 1024 * 1024;
}

public enum ToolKind { Other, Read, Search, Change, Command, Web, Mcp, Subagent }

public enum ToolState { Unknown, Running, Done, Failed, Cancelled, Interrupted }

/// <summary>A changed part of a file, or the whole file when it is small.</summary>
/// <param name="OldText">Null for a new file.</param>
/// <param name="Line">Where the part begins, when that is known. Counts from 1.</param>
/// <param name="Cut">The change was longer than what is kept.</param>
public sealed record FileDiff(string Path, string? OldText, string NewText, int? Line = null, bool? Cut = null);

/// <summary>The agent waits for the person in front of the chat.</summary>
/// <param name="ToolCallId">The tool call that asks, when there is one.</param>
/// <param name="Answers">Set when <paramref name="State"/> is <see cref="AskingState.Answered"/>.</param>
public abstract record Asking(
    string Id, string Text, IReadOnlyList<AskingField> Fields, AskingState State, string? ToolCallId,
    IReadOnlyList<FieldAnswer>? Answers) : EventData;

public sealed record Question(
    string Id, string Text, IReadOnlyList<AskingField> Fields, AskingState State, string? ToolCallId = null,
    IReadOnlyList<FieldAnswer>? Answers = null) : Asking(Id, Text, Fields, State, ToolCallId, Answers);

/// <summary>Like a question, with one field. Rare, because agents run without permission prompts.</summary>
public sealed record Permission(
    string Id, string Text, IReadOnlyList<AskingField> Fields, AskingState State, string? ToolCallId = null,
    IReadOnlyList<FieldAnswer>? Answers = null) : Asking(Id, Text, Fields, State, ToolCallId, Answers);

public enum AskingState { Unknown, Open, Answered, Dismissed }

/// <param name="Choices">Empty for a field that only takes text.</param>
/// <param name="Multiple">More than one choice may be picked.</param>
/// <param name="FreeText">Takes an own answer, instead of a choice or in addition to it.</param>
public sealed record AskingField(
    string Id, string Title, IReadOnlyList<Choice> Choices, bool Multiple, bool FreeText, string? Description = null);

public sealed record Choice(string Value, string Label, string? Description = null);

/// <param name="Values">The <see cref="Choice.Value"/> of each picked choice.</param>
public sealed record FieldAnswer(string FieldId, IReadOnlyList<string> Values, string? Text = null);

/// <summary>A property that is null didn't change.</summary>
public sealed record SessionChanged(string? Title = null, string? Model = null, string? Effort = null) : EventData;

/// <param name="ContextUsed">In tokens.</param>
/// <param name="ContextSize">In tokens.</param>
public sealed record Usage(long ContextUsed, long ContextSize, Cost? Cost = null) : EventData;

public sealed record Cost(decimal Amount, string Currency);

/// <summary>What the agent wants to do, in its own words. Always the whole list, never a change. Empty when there is none any more.</summary>
public sealed record TaskList(IReadOnlyList<AgentTask> Tasks) : EventData;

public sealed record AgentTask(string Text, TaskState State);

public enum TaskState { Unknown, Open, InProgress, Done }

/// <summary>
/// State of the login. Belongs to the login, not to the session, so it is not part of the chat log. A property that is null is not
/// known yet and changes nothing.
/// </summary>
/// <param name="Models">What this login can use.</param>
/// <param name="Efforts">The levels of effort, empty for an agent without them.</param>
public sealed record Account(
    LoginState Login, IReadOnlyList<AccountLimit>? Limits = null, IReadOnlyList<AgentOption>? Models = null,
    IReadOnlyList<AgentOption>? Efforts = null) : EventData;

public sealed record AgentOption(string Id, string Name, string? Description = null);

public enum LoginState { Unknown, Valid, Expired }

public sealed record AccountLimit(string Id, string Label, double UsedPercent, DateTimeOffset? ResetsAt = null);

/// <summary>How full the drive is. Belongs to the session as it is now, so it is not part of the chat log.</summary>
public sealed record DriveUsed(int Percent) : EventData;

/// <summary>A message of the agent we have no type for, kept as it came.</summary>
/// <param name="Name">What the agent calls it.</param>
public sealed record OtherMessage(string Name, JsonElement Message) : EventData;
