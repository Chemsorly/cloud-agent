namespace CloudAgent.Contracts;

/// <summary>What the Controller sees in the cluster. The answer is a <see cref="ControllerPlan"/>.</summary>
public sealed record ControllerReport(IReadOnlyList<SeenSession> Sessions);

/// <param name="HasDrive">The volume exists.</param>
/// <param name="Address">Where the API reaches the runner, when the pod is ready.</param>
/// <param name="Architecture">Of the node the pod runs on. The first one is kept for good.</param>
/// <param name="Outdated">The pod runs another image than a new one would.</param>
/// <param name="Problem">Set when the pod can't start.</param>
/// <param name="Detail">What Kubernetes says about the problem.</param>
/// <param name="OutOfMemoryAt">When Kubernetes last ended the container for using too much memory.</param>
public sealed record SeenSession(
    Guid SessionId, PodState Pod, bool HasDrive, string? Address = null, string? Architecture = null, bool? Outdated = null,
    PodProblem? Problem = null, string? Detail = null, DateTimeOffset? OutOfMemoryAt = null);

public enum PodState { Unknown, None, Starting, Ready, CantStart, Stopping }

/// <summary>What should be there. Pods and drives of sessions that are not listed are left alone.</summary>
public sealed record ControllerPlan(IReadOnlyList<WantedSession> Sessions);

/// <param name="RunnerKey">The key the runner shows to the API. Only for sessions that should be awake.</param>
public sealed record WantedSession(Guid SessionId, WantedState State, string Agent, Machine Machine, string? RunnerKey = null);

/// <summary><see cref="Deleted"/> has to be said: a missing session never costs a drive.</summary>
public enum WantedState { Unknown, Awake, Asleep, Deleted }
