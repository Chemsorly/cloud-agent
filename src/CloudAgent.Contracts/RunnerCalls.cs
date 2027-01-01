namespace CloudAgent.Contracts;

/// <summary>First call of the runner. A new <paramref name="StartId"/> tells the API that a turn still open was interrupted.</summary>
/// <param name="StartId">Made up by the runner whenever it starts.</param>
/// <param name="Architecture">Of the node, as Kubernetes names it. The first one is kept for good.</param>
/// <param name="TakesLogin">True when it takes the login from the answer. An older runner has the one of the installation in its pod.</param>
public sealed record RunnerStart(Guid StartId, string Version, string? Architecture = null, bool? TakesLogin = null);

/// <param name="Agent">For example <c>claude</c>.</param>
/// <param name="LastTurn">The runner numbers its turns from here on. 0 for a new session.</param>
/// <param name="Model">Null for the agent's own default.</param>
/// <param name="Settings">With all values, and only the servers of this session.</param>
/// <param name="Login">
/// The one login this session works with, as variables for the agent. Empty when there is none. Null from an API that is older than that.
/// </param>
public sealed record RunnerSession(Guid SessionId, string Agent, int LastTurn, Machine Machine, ModelChoice? Model = null,
    UserSettings? Settings = null, IReadOnlyList<Variable>? Login = null);

/// <summary>Sent again, unchanged, until the API confirms it with a <see cref="BatchResult"/>. The next one follows after that.</summary>
/// <param name="Number">Counts up from 1 per start of the runner. The API ignores a number it already has.</param>
/// <param name="Draft">
/// Everything in progress right now: text being written, running tools. Replaces the draft before it; empty when nothing is.
/// </param>
/// <param name="Handled">Inbox items that are done. Prompts are not listed: <see cref="TurnStarted"/> takes them.</param>
public sealed record RunnerBatch(
    Guid StartId, long Number, IReadOnlyList<RunnerEvent> Events, IReadOnlyList<Entry> Draft, IReadOnlyList<long>? Handled = null,
    DriveUse? Drive = null);

/// <param name="Refused">
/// Prompts of <see cref="TurnStarted"/> that must not run, because they were withdrawn in the meantime. Those turns don't exist.
/// </param>
public sealed record BatchResult(IReadOnlyList<Guid>? Refused = null);

/// <summary>In bytes.</summary>
public sealed record DriveUse(long Used, long Size);

/// <summary>What waits for the runner, oldest first.</summary>
public sealed record Inbox(IReadOnlyList<InboxItem> Items);

/// <summary>Only the property that belongs to <paramref name="Kind"/> is set.</summary>
/// <param name="Turn">For <see cref="InboxKind.Stop"/>: the turn it is meant for. A later one goes on.</param>
public sealed record InboxItem(
    long Id, InboxKind Kind, Prompt? Prompt = null, Answer? Answer = null, ModelChoice? Model = null, int? Turn = null);

/// <summary>A runner leaves alone what is unknown to it.</summary>
public enum InboxKind { Unknown, Prompt, Answer, Stop, Model }

/// <summary>A folder of the workspace.</summary>
/// <param name="Items">Folders first, then by name.</param>
/// <param name="Cut">There are more than are listed here.</param>
public sealed record Folder(IReadOnlyList<FolderItem> Items, DriveSpace? Drive = null, bool? Cut = null);

/// <summary>In bytes.</summary>
public sealed record DriveSpace(long Used, long Size);

/// <param name="Size">In bytes, 0 for a folder and a link.</param>
public sealed record FolderItem(string Name, bool IsFolder, long Size, DateTimeOffset Changed);
