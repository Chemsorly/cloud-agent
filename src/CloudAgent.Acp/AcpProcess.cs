using System.Diagnostics;

namespace CloudAgent.Acp;

/// <summary>How to start a tool that speaks ACP.</summary>
/// <param name="Environment">Added to our own environment; a null value removes a variable.</param>
public sealed record AcpLaunch(
    string FileName,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory = null,
    IReadOnlyDictionary<string, string?>? Environment = null);

/// <summary>A running tool, with its stdin and stdout for an <see cref="AcpConnection"/>.</summary>
public sealed class AcpProcess : IAsyncDisposable
{
    private static readonly TimeSpan ExitGrace = TimeSpan.FromSeconds(5);
    private readonly Process _process;

    private AcpProcess(Process process) => _process = process;

    public Stream FromAgent => _process.StandardOutput.BaseStream;

    public Stream ToAgent => _process.StandardInput.BaseStream;

    /// <param name="onLog">Gets the tool's log lines (stderr). They are always read: a full pipe would stop the tool.</param>
    public static AcpProcess Start(AcpLaunch launch, Action<string>? onLog = null)
    {
        var info = new ProcessStartInfo(launch.FileName, launch.Arguments)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            WorkingDirectory = launch.WorkingDirectory ?? string.Empty
        };
        foreach (var (name, value) in launch.Environment ?? new Dictionary<string, string?>())
            info.Environment[name] = value;

        var process = new Process { StartInfo = info };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not null)
                onLog?.Invoke(e.Data);
        };
        process.Start();
        process.BeginErrorReadLine();
        return new AcpProcess(process);
    }

    /// <summary>Gives the tool a moment to exit after its stdin was closed, then ends it with everything it started.</summary>
    public async ValueTask DisposeAsync()
    {
        try
        {
            _process.StandardInput.Close();
        }
        catch (IOException)
        {
            // It is gone already.
        }

        using var grace = new CancellationTokenSource(ExitGrace);
        try
        {
            await _process.WaitForExitAsync(grace.Token);
        }
        catch (OperationCanceledException)
        {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync(CancellationToken.None);
        }
        _process.Dispose();
    }
}
