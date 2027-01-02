using System.Diagnostics;

namespace CloudAgent.TestHost;

/// <summary>Starts the runner as in the pod, only with the scripted agent, and with a folder as its drive.</summary>
internal static class RunnerProgram
{
    /// <summary>The login of the installation.</summary>
    public const string AgentToken = "token-of-the-agent-0123456789";

    /// <param name="isGuest">The drive was made for another session.</param>
    public static Process Start(Guid session, string api, string key, string drive, int port, Action<string> output, bool isGuest = false)
    {
        var runner = Path.Combine(AppContext.BaseDirectory, "cloud-agent-runner.dll");
        // A normal user. Root could read everything anyway.
        var info = Environment.IsPrivilegedProcess
            ? new ProcessStartInfo("setpriv", ["--reuid=1000", "--regid=1000", "--clear-groups", "dotnet", runner])
            : new ProcessStartInfo("dotnet", [runner]);
        if (Environment.IsPrivilegedProcess && OperatingSystem.IsLinux())
            File.SetUnixFileMode(drive, (UnixFileMode)0b111_111_111);
        info.WorkingDirectory = drive;
        info.RedirectStandardOutput = info.RedirectStandardError = true;
        foreach (var (name, value) in new Dictionary<string, string>
                 {
                     ["SESSION_ID"] = $"{session}", ["API_URL"] = api, ["RUNNER_KEY"] = key,
                     ["AGENT_COMMAND"] = $"dotnet {Path.Combine(AppContext.BaseDirectory, "CloudAgent.FakeAgent.dll")}",
                     ["DRIVE"] = drive, ["RUNNER_PORT"] = $"{port}",
                     ["DOTNET_EnableDiagnostics"] = "0"
                 })
            info.Environment[name] = value;
        if (isGuest)
            info.Environment["SESSION_FOLDER"] = Path.Combine(drive, "sessions", $"{session}");
        var process = Process.Start(info)!;
        process.OutputDataReceived += (_, e) => output(e.Data ?? "");
        process.ErrorDataReceived += (_, e) => output(e.Data ?? "");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    /// <summary>With SIGTERM, like Kubernetes.</summary>
    public static void AskToEnd(Process process)
    {
        using var kill = Process.Start("kill", $"{process.Id}");
        kill.WaitForExit();
    }
}
