using System.Text;
using System.Text.Json;

namespace CloudAgent.Acp;

/// <summary>Who sent a message: the client (us) or the agent (the tool).</summary>
public enum AcpDirection { ClientToAgent, AgentToClient }

/// <summary>Sees every line of a connection, before it is sent and before it is handled.</summary>
public interface IAcpTrace
{
    void Record(AcpDirection direction, string line);
}

/// <summary>
/// Writes a connection to a file, one JSON object per line: <c>{"t":"…","dir":"client|agent","msg":{…}}</c>.
/// <c>msg</c> is the message as it was on the wire; a line that is not JSON is stored as <c>text</c>. Every line is
/// flushed, so a recording is complete up to the moment a container is killed.
/// </summary>
public sealed class AcpRecorder : IAcpTrace, IDisposable
{
    private const string Mask = "<hidden>";
    private readonly Lock _lock = new();
    private readonly StreamWriter _writer;
    private readonly TimeProvider _time;
    private readonly string[] _secrets;

    /// <param name="secrets">Values that must never reach the file; each occurrence is replaced.</param>
    public AcpRecorder(string path, IEnumerable<string>? secrets = null, TimeProvider? time = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _writer = new StreamWriter(path, append: false, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        _time = time ?? TimeProvider.System;
        _secrets = secrets?.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray() ?? [];
    }

    public void Record(AcpDirection direction, string line)
    {
        foreach (var secret in _secrets)
            line = line.Replace(secret, Mask, StringComparison.Ordinal);

        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("t", _time.GetUtcNow());
            json.WriteString("dir", direction == AcpDirection.ClientToAgent ? "client" : "agent");
            if (IsJson(line))
            {
                json.WritePropertyName("msg");
                json.WriteRawValue(line, skipInputValidation: true);
            }
            else
            {
                json.WriteString("text", line);
            }
            json.WriteEndObject();
        }

        lock (_lock)
            _writer.WriteLine(Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length));
    }

    private static bool IsJson(string line)
    {
        try
        {
            using var _ = JsonDocument.Parse(line);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        lock (_lock)
            _writer.Dispose();
    }
}
