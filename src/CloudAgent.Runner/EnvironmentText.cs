using System.Globalization;
using CloudAgent.Contracts;

namespace CloudAgent.Runner;

/// <summary>Tells the agent where it is. Written new at every start, because the machine can change.</summary>
internal static class EnvironmentText
{
    public static string For(RunnerSession session, RunnerSettings runner, string system, string architecture, string timeZone)
    {
        var machine = session.Machine;
        var settings = session.Settings ?? UserSettings.Empty;
        var lines = new List<string>
        {
            "# Your machine",
            "",
            "You run in a container that belongs to this one session. Nobody sits in front of it: a command that waits for input hangs. "
            + "The person you work for reads along in a browser and can be away for hours.",
            "",
            $"- System: {system}, processor {architecture}, time zone {timeZone}",
            $"- At most {Number(machine.CpuLimit)} {(machine.CpuLimit == 1 ? "CPU" : "CPUs")} and {Number(machine.MemoryLimitMi / 1024m)} GB memory. "
            + "Programs that need more memory are ended without a warning.",
            $"- Workspace: `{runner.Workspace}`. The person can see and download the files there, so results belong into it.",
            $"- Home: `{runner.Home}`. Workspace and home are on a drive with {machine.DriveGi} GB and stay for good.",
            "- Everything else is temporary. After some time without activity the container is removed, and the next message starts a new "
            + "one: running programs, `/tmp` and whatever was installed into the system are gone then.",
            machine.Root
                ? "- Installing: `sudo apt-get install` works, but is lost with the container. `user-apt install <package>` installs Ubuntu "
                  + "packages into your home, where they stay; run `. ~/.user-apt/env` in the shell that needs them."
                : "- Installing: there is no root and no sudo. `user-apt install <package>` installs Ubuntu packages into your home, where they "
                  + "stay; run `. ~/.user-apt/env` in the shell that needs them. Tools like npm and pip have to install into your home too.",
            "- Network: the internet is open, private networks are not.",
            "- The person has no terminal here, so commands like `/model` or `/config` mean nothing to them. Model, effort and machine are changed "
            + "in the app around this chat."
        };
        if (runner.Folder != runner.Drive)
            lines.Add($"- You work with the files of an earlier session. What else is in `{runner.Drive}` belongs to other sessions, leave it alone.");
        if (settings.Variables.Count > 0)
            lines.Add($"- Environment variables the person has set for you: {Names(settings.Variables.Select(v => v.Name))}. "
                + "Use them by name and never print their values.");
        if (settings.Servers.Count > 0)
            lines.Add($"- MCP servers: {Names(settings.Servers.Select(s => s.Name))}");
        return string.Join('\n', lines) + "\n";
    }

    /// <summary>What the person has written about the MCP servers. Null when that is nothing.</summary>
    public static string? ForServers(UserSettings settings)
    {
        var texts = settings.Servers.Where(s => !string.IsNullOrWhiteSpace(s.Instructions))
            .Select(s => $"# MCP server `{s.Name}`\n\n{s.Instructions!.Trim()}").ToList();
        return texts is [] ? null : string.Join("\n\n", texts);
    }

    private static string Names(IEnumerable<string> names) => string.Join(", ", names.Select(n => $"`{n}`"));

    private static string Number(decimal value) => value.ToString("0.##", CultureInfo.InvariantCulture);
}
