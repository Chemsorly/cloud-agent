using System.Runtime.InteropServices;

namespace CloudAgent.Runner;

/// <summary>What the pod tells the runner, in environment variables.</summary>
/// <param name="Folder">
/// For everything of this session except the workspace. The drive itself, or a folder on it when the drive was made for another session.
/// </param>
internal sealed record RunnerSettings(Guid Session, Uri Api, string Key, string Agent, string Drive, string Folder, int Port)
{
    private const int PrSetDumpable = 4;

    public string Home => Path.Combine(Folder, "home");
    public string Workspace => Path.Combine(Drive, "workspace");
    public string Uploads => Path.Combine(Own, "uploads");

    /// <summary>Our own files. The agent could change them, so nothing here may matter for security.</summary>
    public string Own => Path.Combine(Folder, ".cloud-agent");

    /// <summary>
    /// Reads the settings and takes the key away from everything the agent starts: those processes run as the same user. Has to
    /// be the first thing the program does.
    /// </summary>
    public static RunnerSettings TakeFromEnvironment()
    {
        var drive = Environment.GetEnvironmentVariable("DRIVE") ?? "/drive";
        var settings = new RunnerSettings(
            Guid.Parse(Get("SESSION_ID")), new Uri(Get("API_URL")), Get("RUNNER_KEY"), Get("AGENT_COMMAND"),
            drive, Environment.GetEnvironmentVariable("SESSION_FOLDER") ?? drive,
            int.Parse(Environment.GetEnvironmentVariable("RUNNER_PORT") ?? "8090"));

        // .NET has a copy of the environment, and native code the original. Both lose the key.
        Environment.SetEnvironmentVariable("RUNNER_KEY", null);
        if (OperatingSystem.IsLinux())
        {
            _ = unsetenv("RUNNER_KEY");
            // Closes /proc/<pid>/environ and mem, which still have the key, and forbids debuggers.
            if (prctl(PrSetDumpable, 0, 0, 0, 0) != 0)
                throw new InvalidOperationException("The process could not be closed to others.");
        }
        return settings;
    }

    private static string Get(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value
        ? value
        : throw new InvalidOperationException($"The variable {name} is missing.");

    [DllImport("libc")]
    private static extern int prctl(int option, nuint a, nuint b, nuint c, nuint d);

    [DllImport("libc")]
    private static extern int unsetenv([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
}
