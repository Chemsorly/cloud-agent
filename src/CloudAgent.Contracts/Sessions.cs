namespace CloudAgent.Contracts;

// Used by more than one of the connections.

/// <param name="Id">Made by the browser, so sending again after a lost connection doesn't store it twice.</param>
public sealed record Prompt(Guid Id, string Text, IReadOnlyList<AttachedFile>? Files = null);

/// <param name="Size">In bytes.</param>
public sealed record AttachedFile(Guid Id, string Name, string MediaType, long Size)
{
    public const long MostBytes = 25 * 1024 * 1024;

    /// <summary>The most all files of one person together may have.</summary>
    public const long MostBytesTogether = 1024L * 1024 * 1024;
}

/// <param name="Fields">Null when the question was dismissed.</param>
public sealed record Answer(string AskingId, IReadOnlyList<FieldAnswer>? Fields = null);

/// <param name="Effort">Null for agents or models without this setting.</param>
public sealed record ModelChoice(string Model, string? Effort = null);

/// <summary>What the pod of a session gets. CPU in cores, sizes in MiB and GiB.</summary>
/// <param name="Architecture">As Kubernetes names it, for example <c>arm64</c>. Null for any.</param>
/// <param name="Root">The agent may use <c>sudo</c>.</param>
public sealed record Machine(
    decimal CpuRequest, decimal CpuLimit, int MemoryRequestMi, int MemoryLimitMi, int DriveGi, bool Root,
    string? Architecture = null)
{
    /// <summary>Less doesn't start an agent.</summary>
    public const int LeastMemoryMi = 256;

    /// <summary>Checked by the page, the API and the Controller.</summary>
    /// <param name="limit">The most an installation allows.</param>
    /// <returns>What is wrong, in a sentence for people. Null when it is fine.</returns>
    public string? ProblemWithin(Machine limit) => this switch
    {
        { CpuRequest: <= 0 } or { CpuLimit: <= 0 } => "CPUs have to be more than 0.",
        _ when CpuRequest > CpuLimit => "More CPUs are reserved than allowed at most.",
        _ when CpuLimit > limit.CpuLimit => FormattableString.Invariant($"At most {limit.CpuLimit:0.##} CPUs are possible."),
        { MemoryRequestMi: <= 0 } => "Reserved memory has to be more than 0.",
        { MemoryLimitMi: < LeastMemoryMi } => "At least 0.25 GB memory are needed.",
        _ when MemoryRequestMi > MemoryLimitMi => "More memory is reserved than allowed at most.",
        _ when MemoryLimitMi > limit.MemoryLimitMi => FormattableString.Invariant($"At most {limit.MemoryLimitMi / 1024m:0.##} GB memory are possible."),
        { DriveGi: < 1 } => "The drive needs at least 1 GB.",
        _ when DriveGi > limit.DriveGi => $"At most {limit.DriveGi} GB drive are possible.",
        { Root: true } when !limit.Root => "This installation doesn't allow sudo.",
        { Architecture: not (null or "amd64" or "arm64") } => "This processor is not known.",
        _ => null
    };

    /// <summary>What can't be changed any more once a session exists.</summary>
    /// <param name="hasStarted">The drive holds programs for the processor of the first start.</param>
    public string? ProblemAfter(Machine before, bool hasStarted) => this switch
    {
        _ when DriveGi < before.DriveGi => "The drive can only grow.",
        { Root: false } when before.Root => "Sudo can't be switched off again: files of root would be in the way.",
        _ when hasStarted && Architecture != before.Architecture => "The processor can't change after the first start.",
        _ => null
    };
}

/// <summary>Why a pod can't start, or doesn't answer any more: its node is gone.</summary>
public enum PodProblem { Other, NoRoom, Image, Drive, Node }

/// <summary>For a dashboard: the sessions of all people in numbers, without the deleted ones.</summary>
/// <param name="Working">Awake, and starting or in a turn. Not those in <paramref name="NeedsYou"/>.</param>
/// <param name="NeedsYou">Waiting for an answer, awake or asleep, or unable to start. Results nobody has read don't count.</param>
/// <param name="Awake">All that are awake, whatever they are doing.</param>
/// <param name="Asleep">All that are not awake.</param>
public sealed record StatusSummary(int Working, int NeedsYou, int Awake, int Asleep);
