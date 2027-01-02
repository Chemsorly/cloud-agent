namespace CloudAgent.Contracts;

/// <param name="Id">Made by the browser, like <see cref="Prompt.Id"/>.</param>
/// <param name="Machine">Null for the defaults of the installation.</param>
/// <param name="Servers">The MCP servers it gets, by <see cref="McpServer.Id"/>. Null for all.</param>
/// <param name="Storage">Works with the files that are there already, see <see cref="StorageInfo"/>. Null for a new, empty one.</param>
/// <param name="SharedStorage">For a new storage: several sessions can work with it at the same time. Can't be changed later.</param>
public sealed record NewSession(
    Guid Id, string Agent, Prompt Prompt, ModelChoice? Model = null, Machine? Machine = null, IReadOnlyList<Guid>? Servers = null,
    Guid? Storage = null, bool? SharedStorage = null);

public sealed record SessionList(IReadOnlyList<SessionInfo> Sessions);

/// <param name="Name">The beginning of the first prompt, until the agent gives a better one.</param>
/// <param name="LastSeq">Of the newest entry in the chat log.</param>
/// <param name="SeenSeq">Of the newest entry that was seen, on any device.</param>
/// <param name="AwakeUntil">When the session falls asleep if nothing happens.</param>
/// <param name="Waiting">Prompts the agent hasn't started yet, oldest first.</param>
/// <param name="Problem">Set when the pod can't start.</param>
/// <param name="ProblemDetail">What the cluster says about it.</param>
/// <param name="LastLine">What the agent said or did last, shortened to one line of plain text.</param>
/// <param name="LastEnd">How the last turn ended. Null while one is running.</param>
/// <param name="WorkingSince">When the running turn began.</param>
/// <param name="SeenAt">When <paramref name="SeenSeq"/> was last moved.</param>
/// <param name="DriveUsed">In percent.</param>
/// <param name="HasStarted">True when a pod has run before, so the processor is fixed.</param>
/// <param name="HasQuestion">True while a question waits for an answer, also when the session has fallen asleep in the meantime.</param>
/// <param name="Servers">As in <see cref="NewSession"/>.</param>
/// <param name="Login">What the running agent was started with. Null when none is running: the next one gets what counts then.</param>
/// <param name="Storage">Where its files are. Other sessions can have the same.</param>
/// <param name="WaitsFor">The session that has the storage now, while this one wants it. Only one at a time can, unless it is shared.</param>
public sealed record SessionInfo(
    Guid Id, string Agent, SessionState State, DateTimeOffset LastActivity, long LastSeq, long SeenSeq, Machine Machine,
    string? Name = null, ModelChoice? Model = null, DateTimeOffset? AwakeUntil = null, IReadOnlyList<Prompt>? Waiting = null,
    PodProblem? Problem = null, string? ProblemDetail = null, string? LastLine = null, TurnEnd? LastEnd = null,
    DateTimeOffset? WorkingSince = null, DateTimeOffset? SeenAt = null, bool? HasStarted = null, int? DriveUsed = null,
    bool? HasQuestion = null, IReadOnlyList<Guid>? Servers = null, LoginSource? Login = null,
    Guid? Storage = null, Guid? WaitsFor = null);

/// <summary>The files of one or more sessions, on a drive. It stays when its sessions are deleted, until somebody deletes it too.</summary>
/// <param name="Name">Null when nobody gave it one and no session has it any more.</param>
/// <param name="SizeGi">Counts for all its sessions, like <paramref name="Root"/>.</param>
/// <param name="Root">A session with sudo has worked here. Without it, the files of root would be in the way.</param>
/// <param name="Used">In percent. Null before the first session.</param>
/// <param name="Shared">True when several sessions can work with it at the same time.</param>
public sealed record StorageInfo(
    Guid Id, int SizeGi, bool Root, DateTimeOffset CreatedAt, string? Name = null, int? Used = null, bool? Shared = null);

public sealed record StorageList(IReadOnlyList<StorageInfo> Storages);

/// <param name="Seq">Everything up to this entry was on a screen.</param>
public sealed record Seen(long Seq);

public sealed record NewName(string Name);

public sealed record PasswordLogin(string Password);

public sealed record Me(string? Name, string? UserName, string SignedInWith, string Subject, DateTimeOffset? Until);

/// <summary>What a browser gets from <see cref="Routes.SessionsStream"/>: first all sessions, then what has changed.</summary>
/// <param name="Offer">Null when nothing changed.</param>
public sealed record SessionListPart(
    IReadOnlyList<SessionInfo> Changed, IReadOnlyList<Guid>? Gone = null, Offer? Offer = null);

/// <summary>What a new session can choose from.</summary>
/// <param name="Limit">The most a session may get.</param>
/// <param name="CanShareStorage">True when <see cref="NewSession.SharedStorage"/> is possible.</param>
public sealed record Offer(IReadOnlyList<AgentInfo> Agents, Machine Default, Machine Limit, bool? CanShareStorage = null);

/// <param name="Id">For example <c>claude</c>.</param>
/// <param name="Account">What the agent last said about its login. Null before the first session with this login.</param>
/// <param name="LimitsAt">When the limits had their values.</param>
/// <param name="Login">The one that counts for this person. Null from an older API.</param>
public sealed record AgentInfo(string Id, Account? Account = null, DateTimeOffset? LimitsAt = null, AgentLogin? Login = null);

public enum SessionState
{
    Unknown,
    Asleep,
    Starting,
    CantStart,
    /// <summary>Awake, no turn is running.</summary>
    Ready,
    Working,
    /// <summary>The agent has asked something.</summary>
    WaitingForYou
}

/// <param name="Events">Oldest first. Empty when there are no more.</param>
public sealed record EventPage(IReadOnlyList<SessionEvent> Events);

/// <summary>
/// What a browser gets from <see cref="Routes.Stream"/>, as server-sent events. All of one message belongs together: a text that is
/// finished leaves the draft in the same message in which it arrives as an entry.
/// </summary>
/// <param name="Events">New entries of the chat log. The next connection asks for everything after the last one.</param>
/// <param name="Draft">Everything in progress, replaces the draft before it. Null when nothing changed.</param>
/// <param name="Session">Null when nothing changed.</param>
public sealed record StreamPart(
    IReadOnlyList<SessionEvent> Events, IReadOnlyList<Entry>? Draft = null, SessionInfo? Session = null);
