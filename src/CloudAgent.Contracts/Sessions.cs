namespace CloudAgent.Contracts;

// Used by more than one of the connections.

/// <param name="Id">Made by the browser, so sending again after a lost connection doesn't store it twice.</param>
public sealed record Prompt(Guid Id, string Text, IReadOnlyList<AttachedFile>? Files = null);

/// <param name="Size">In bytes.</param>
public sealed record AttachedFile(Guid Id, string Name, string MediaType, long Size);

/// <param name="Fields">Null when the question was dismissed.</param>
public sealed record Answer(string AskingId, IReadOnlyList<FieldAnswer>? Fields = null);

/// <param name="Effort">Null for agents or models without this setting.</param>
public sealed record ModelChoice(string Model, string? Effort = null);

/// <summary>What the pod of a session gets. CPU in cores, sizes in MiB and GiB.</summary>
/// <param name="Architecture">As Kubernetes names it, for example <c>arm64</c>. Null for any.</param>
/// <param name="Root">The agent may use <c>sudo</c>.</param>
public sealed record Machine(
    decimal CpuRequest, decimal CpuLimit, int MemoryRequestMi, int MemoryLimitMi, int DriveGi, bool Root,
    string? Architecture = null);

/// <summary>Why a pod can't start.</summary>
public enum PodProblem { Other, NoRoom, Image, Drive }
