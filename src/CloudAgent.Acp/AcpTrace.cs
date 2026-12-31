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
    private readonly string _path;
    private readonly long? _keep;
    private readonly TimeProvider _time;
    private readonly string[] _secrets;
    private StreamWriter _writer;

    /// <param name="keep">
    /// Goes on with an existing file and keeps about this many bytes of the newest messages, in two files. Null starts a new file
    /// that grows without limit.
    /// </param>
    /// <param name="secrets">Values that must never reach the file; each occurrence is replaced.</param>
    public AcpRecorder(string path, IEnumerable<string>? secrets = null, TimeProvider? time = null, long? keep = null)
    {
        _path = path;
        _keep = keep;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        _writer = Open(append: keep is not null);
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
        {
            if (_writer.BaseStream.Position > _keep / 2)
            {
                _writer.Dispose();
                File.Move(_path, $"{_path}.old", overwrite: true);
                _writer = Open(append: false);
            }
            _writer.WriteLine(Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length));
        }
    }

    private StreamWriter Open(bool append) => new(_path, append, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };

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
