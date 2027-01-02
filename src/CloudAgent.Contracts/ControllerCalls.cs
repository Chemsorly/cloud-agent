namespace CloudAgent.Contracts;

/// <summary>What the Controller sees in the cluster. The answer is a <see cref="ControllerPlan"/>.</summary>
/// <param name="TakesStorage">True when it knows <see cref="WantedSession.Storage"/>. An older one would give each session a drive of its own.</param>
public sealed record ControllerReport(IReadOnlyList<SeenSession> Sessions, bool? TakesStorage = null);

/// <param name="SessionId">Or the id of a storage that has a drive and no session with the same id any more.</param>
/// <param name="HasDrive">There is a drive with this id.</param>
/// <param name="Address">Where the API reaches the runner, when the pod is ready.</param>
/// <param name="Outdated">The pod runs another image than a new one would.</param>
/// <param name="Problem">Set when the pod can't start.</param>
/// <param name="Detail">What Kubernetes says about the problem.</param>
/// <param name="OutOfMemoryAt">When Kubernetes last ended the container for using too much memory.</param>
public sealed record SeenSession(
    Guid SessionId, PodState Pod, bool HasDrive, string? Address = null, bool? Outdated = null,
    PodProblem? Problem = null, string? Detail = null, DateTimeOffset? OutOfMemoryAt = null);

public enum PodState { Unknown, None, Starting, Ready, CantStart, Stopping }

/// <summary>What should be there. Pods and drives of sessions that are not listed are left alone.</summary>
public sealed record ControllerPlan(IReadOnlyList<WantedSession> Sessions);

/// <param name="RunnerKey">The key the runner shows to the API. Only for sessions that should be awake.</param>
/// <param name="Storage">
/// Whose drive it gets. The id of the session itself, or of an older one whose files it works with. Null from an API that is older than that.
/// </param>
/// <param name="SharedStorage">True when the drive has to work for the pods of several sessions at the same time.</param>
public sealed record WantedSession(
    Guid SessionId, WantedState State, string Agent, Machine Machine, string? RunnerKey = null, Guid? Storage = null, bool? SharedStorage = null);

/// <summary><see cref="Deleted"/> is about the drive, and has to be said: a missing session never costs one.</summary>
public enum WantedState { Unknown, Awake, Asleep, Deleted }
