using System.Globalization;
using CloudAgent.Chat;
using CloudAgent.Contracts;

namespace CloudAgent.Web;

public enum SessionGroup { NeedsYou, Working, Earlier }

/// <summary>How the state of a session is shown.</summary>
public static class SessionWords
{
    // Also works where no names of cultures are installed.
    private static readonly CultureInfo English = CultureInfo.InvariantCulture;

    /// <param name="shown">The session on the screen. What happens there is seen.</param>
    public static bool IsNew(this SessionInfo session, Guid? shown = null) => session.LastSeq > session.SeenSeq && session.Id != shown;

    public static SessionGroup Group(this SessionInfo session, Guid? shown = null) => session.State switch
    {
        SessionState.WaitingForYou or SessionState.CantStart => SessionGroup.NeedsYou,
        SessionState.Working or SessionState.Starting => SessionGroup.Working,
        _ => session.HasQuestion == true || session.IsNew(shown) ? SessionGroup.NeedsYou : SessionGroup.Earlier
    };

    /// <summary>The class of the light.</summary>
    public static string? Light(this SessionInfo session) => session.State switch
    {
        SessionState.WaitingForYou => "ask",
        SessionState.CantStart => "bad",
        SessionState.Working or SessionState.Starting => "work",
        SessionState.Ready => "awake",
        _ => null
    };

    public static string State(this SessionInfo session) => session.State switch
    {
        SessionState.Asleep => "Asleep",
        SessionState.Starting => session.WaitsFor is null ? "Starting" : "Waiting",
        SessionState.CantStart => session.Problem == PodProblem.Node ? "No answer" : "Can't start",
        SessionState.Ready => "Awake",
        SessionState.Working => "Working",
        SessionState.WaitingForYou => "Waiting for you",
        _ => ""
    };

    /// <summary>One line below the name.</summary>
    public static string? Line(this SessionInfo session) => session switch
    {
        { State: SessionState.CantStart } => ProblemTitle(session),
        { WaitsFor: not null } => "Another session works in the workspace",
        { State: SessionState.Working or SessionState.WaitingForYou } or { HasQuestion: true } => session.LastLine,
        { LastEnd: TurnEnd.Interrupted } => "Interrupted",
        { LastEnd: TurnEnd.OutOfMemory } => "Interrupted: out of memory",
        { LastEnd: TurnEnd.LimitReached } => "The limit is used up",
        { LastEnd: TurnEnd.LoginExpired } => "The agent is not logged in any more",
        { LastEnd: TurnEnd.Failed } => "The agent reported an error",
        _ => session.LastLine
    };

    public static string ProblemTitle(this SessionInfo session) => session.Problem switch
    {
        PodProblem.NoRoom => "No machine has room for this session",
        PodProblem.Image => "The agent's image can't be loaded",
        PodProblem.Drive => "The drive of this session can't be used",
        PodProblem.Node => "The machine of this session doesn't answer",
        _ => "This session can't start"
    };

    public static string? ProblemText(this SessionInfo session) => session.Problem switch
    {
        PodProblem.NoRoom => $"It asks for {Memory(session.Machine.MemoryRequestMi)} memory and {session.Machine.CpuRequest.ToString("0.##", English)} CPUs"
            + (session.Machine.Architecture is { } processor ? $" on {ProcessorName(processor)}" : "")
            + ". Your message is safe and runs as soon as there is room.",
        PodProblem.Node => "It may only be restarting. If it stays away, the session gets another one after some minutes, and goes on from "
            + "what is on its drive.",
        _ => session.ProblemDetail
    };

    /// <summary>For example "up to 2 CPUs and 4 GB memory, 5 GB drive, any processor".</summary>
    public static string Describe(Machine machine) =>
        $"up to {machine.CpuLimit.ToString("0.##", English)} {(machine.CpuLimit == 1 ? "CPU" : "CPUs")} and {Memory(machine.MemoryLimitMi)} memory, "
        + $"{machine.DriveGi} GB drive, {(machine.Architecture is { } processor ? ProcessorName(processor) : "any processor")}{(machine.Root ? ", sudo" : "")}";

    public static string Memory(int mi) => $"{(mi / 1024m).ToString("0.##", English)} GB";

    /// <summary>For example "3.4 MB".</summary>
    public static string Bytes(long bytes)
    {
        var (value, unit) = ((double)bytes, 0);
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        while (value >= 1000 && unit < units.Length - 1)
            (value, unit) = (value / 1024, unit + 1);
        return $"{value.ToString(value < 10 && unit > 0 ? "0.#" : "0", English)} {units[unit]}";
    }

    public static string ProcessorName(string architecture) => architecture switch
    {
        "amd64" => "x86",
        "arm64" => "ARM",
        _ => architecture
    };

    /// <summary>When something was, as short as possible.</summary>
    public static string Ago(DateTimeOffset time, DateTimeOffset now)
    {
        var (then, today) = (time.ToLocalTime(), now.ToLocalTime().Date);
        return (now - time) switch
        {
            { TotalMinutes: < 1 } => "now",
            { TotalHours: < 1 } past => $"{(int)past.TotalMinutes} min",
            _ when then.Date == today => then.ToString("HH:mm", English),
            _ when then.Date > today.AddDays(-7) => then.ToString("ddd", English),
            _ when then.Year == today.Year => then.ToString("d MMM", English),
            _ => then.ToString("d MMM yyyy", English)
        };
    }

    /// <summary>For example "14:05", "Fri 14:05" or "3 Jan 14:05", for the past and the future.</summary>
    public static string Moment(DateTimeOffset time, DateTimeOffset now)
    {
        var (then, days) = (time.ToLocalTime(), Math.Abs((time.ToLocalTime().Date - now.ToLocalTime().Date).Days));
        return then.ToString(days == 0 ? "HH:mm" : days < 7 ? "ddd HH:mm" : "d MMM HH:mm", English);
    }

    public static string LimitName(AccountLimit limit) => limit.Id switch
    {
        "five_hour" => "5 hours",
        "seven_day" => "7 days",
        _ => limit.Label
    };

    /// <summary>When a used-up subscription can be used again, as far as it is known.</summary>
    public static DateTimeOffset? Reset(this AgentInfo agent, DateTimeOffset now) =>
        agent.Account?.Limits?.Where(l => l.ResetsAt > now).OrderByDescending(l => l.UsedPercent).ThenByDescending(l => l.ResetsAt)
            .FirstOrDefault(l => l.UsedPercent >= 99)?.ResetsAt;

    /// <summary>Whose login a session uses. Null when that is not known.</summary>
    public static string? LoginText(this SessionInfo session, AgentInfo? agent)
    {
        var next = agent?.Login?.Source;
        var now = session.Login ?? next;
        return now switch
        {
            LoginSource.Own => "Yours",
            LoginSource.Installation => "The installation's",
            LoginSource.None => "None",
            _ => null
        } + (next is null || next == now ? "" : ". Another one counts from the next start on");
    }

    // For people a storage is a workspace: that is the part of it they see.
    public static string Title(this StorageInfo storage) => storage.Name ?? $"Workspace from {storage.CreatedAt.ToLocalTime().ToString("d MMM yyyy", English)}";

    /// <summary>For example "5 GB, 17 % full".</summary>
    public static string Describe(this StorageInfo storage) =>
        $"{storage.SizeGi} GB{(storage.Used is { } used ? $", {used} % full" : "")}{(storage.Root ? ", sudo" : "")}{(storage.Shared == true ? ", for several sessions at the same time" : "")}";

    public static string AgentName(string agent) => agent switch
    {
        "claude" => "Claude",
        "opencode" => "OpenCode",
        _ => agent
    };

    /// <summary>What comes after the state in the header.</summary>
    public static string? Detail(this SessionInfo session, DateTimeOffset now) => session switch
    {
        { State: SessionState.Working, WorkingSince: { } since } when now - since >= TimeSpan.FromSeconds(1) => $"for {Words.Of(now - since)}",
        { State: SessionState.Ready, AwakeUntil: { } until } =>
            until - now < TimeSpan.FromMinutes(1) ? "· sleeps soon" : $"· sleeps in {(int)(until - now).TotalMinutes} min",
        { State: SessionState.Asleep, HasQuestion: true } => "· your answer wakes it up",
        { State: SessionState.Asleep } => "· a message wakes it up",
        _ => null
    };
}
