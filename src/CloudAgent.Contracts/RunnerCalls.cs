namespace CloudAgent.Contracts;

/// <summary>First call of the runner. A new <paramref name="StartId"/> tells the API that a turn still open was interrupted.</summary>
/// <param name="StartId">Made up by the runner whenever it starts.</param>
public sealed record RunnerStart(Guid StartId, string Version);

/// <param name="Agent">For example <c>claude</c>.</param>
/// <param name="LastTurn">The runner numbers its turns from here on. 0 for a new session.</param>
/// <param name="Model">Null for the agent's own default.</param>
public sealed record RunnerSession(Guid SessionId, string Agent, int LastTurn, Machine Machine, ModelChoice? Model = null);

/// <summary>Sent again until the API confirms it. The next one follows after that.</summary>
/// <param name="Draft">
/// Everything in progress right now: text being written, running tools. Replaces the draft before it; empty when nothing is.
/// </param>
/// <param name="Handled">Inbox items that are done. Prompts are not listed: <see cref="TurnStarted"/> takes them.</param>
public sealed record RunnerBatch(
    Guid StartId, IReadOnlyList<RunnerEvent> Events, IReadOnlyList<Entry> Draft, IReadOnlyList<long>? Handled = null,
    DriveUse? Drive = null);

/// <summary>In bytes.</summary>
public sealed record DriveUse(long Used, long Size);

/// <summary>What waits for the runner, oldest first.</summary>
public sealed record Inbox(IReadOnlyList<InboxItem> Items);

/// <summary>Only the property that belongs to <paramref name="Kind"/> is set.</summary>
public sealed record InboxItem(
    long Id, InboxKind Kind, Prompt? Prompt = null, Answer? Answer = null, ModelChoice? Model = null);

/// <summary>A runner leaves alone what is unknown to it.</summary>
public enum InboxKind { Unknown, Prompt, Answer, Stop, Model }

/// <summary>A folder of the workspace.</summary>
public sealed record Folder(IReadOnlyList<FolderItem> Items);

/// <param name="Size">In bytes, 0 for a folder.</param>
public sealed record FolderItem(string Name, bool IsFolder, long Size, DateTimeOffset Changed);
