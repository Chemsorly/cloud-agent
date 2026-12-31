namespace CloudAgent.Contracts;

/// <param name="Id">Made by the browser, like <see cref="Prompt.Id"/>.</param>
/// <param name="Machine">Null for the defaults of the installation.</param>
public sealed record NewSession(Guid Id, string Agent, Prompt Prompt, ModelChoice? Model = null, Machine? Machine = null);

public sealed record SessionList(IReadOnlyList<SessionInfo> Sessions);

/// <param name="Name">Null until the agent gives one.</param>
/// <param name="LastSeq">Of the newest entry in the chat log.</param>
/// <param name="SeenSeq">Of the newest entry that was seen, on any device.</param>
/// <param name="AwakeUntil">When the session falls asleep if nothing happens.</param>
/// <param name="Waiting">Prompts the agent hasn't started yet, oldest first.</param>
/// <param name="Problem">Set when the pod can't start.</param>
/// <param name="ProblemDetail">What the cluster says about it.</param>
public sealed record SessionInfo(
    Guid Id, string Agent, SessionState State, DateTimeOffset LastActivity, long LastSeq, long SeenSeq, Machine Machine,
    string? Name = null, ModelChoice? Model = null, DateTimeOffset? AwakeUntil = null, IReadOnlyList<Prompt>? Waiting = null,
    PodProblem? Problem = null, string? ProblemDetail = null);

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

/// <summary>
/// The names of the server-sent events a browser gets from <see cref="Routes.Stream"/>. It ignores names it doesn't know.
/// </summary>
public static class StreamEvents
{
    /// <summary>A <see cref="SessionEvent"/>. Its <c>seq</c> is also the id of the server-sent event.</summary>
    public const string Entry = "entry";

    /// <summary>A list of <see cref="Contracts.Entry"/>: everything in progress. Replaces the draft before it.</summary>
    public const string Draft = "draft";

    /// <summary>A <see cref="SessionInfo"/>, whenever something in it changed.</summary>
    public const string Session = "session";
}
