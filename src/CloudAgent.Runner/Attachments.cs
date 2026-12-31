using System.Text.Json.Nodes;
using CloudAgent.Acp;
using CloudAgent.Contracts;

namespace CloudAgent.Runner;

/// <summary>Puts attached files into the workspace, and tells the agent about them.</summary>
internal sealed class Attachments(ApiClient api, RunnerSettings settings)
{
    /// <summary>Models refuse larger images. The agent can still open the file and make it smaller.</summary>
    private const int LargestImage = 3_500_000;

    /// <returns>In the form of ACP.</returns>
    public async Task<IReadOnlyList<JsonObject>> SaveAsync(IEnumerable<AttachedFile> files, CancellationToken ct)
    {
        var parts = new List<JsonObject>();
        foreach (var file in files)
        {
            var content = await api.ReadFileAsync(file.Id, ct);
            var path = await WriteAsync(file.Name, content, ct);
            if (Images.IsType(file.MediaType) && content.Length <= LargestImage)
                parts.Add(AcpContent.Image(content, file.MediaType));
            parts.Add(AcpContent.Link(new Uri(path).AbsoluteUri, Path.GetFileName(path), file.MediaType, file.Size));
        }
        return parts;
    }

    /// <summary>Never over a file that is there: two screenshots often have the same name.</summary>
    private async Task<string> WriteAsync(string name, byte[] content, CancellationToken ct)
    {
        var folder = Directory.CreateDirectory(Path.Combine(settings.Workspace, "attachments")).FullName;
        for (var number = 1; ; number++)
        {
            var path = Path.Combine(folder, number == 1
                ? name
                : $"{Path.GetFileNameWithoutExtension(name)}-{number}{Path.GetExtension(name)}");
            if (Path.Exists(path))
                continue;
            await File.WriteAllBytesAsync(path, content, ct);
            return path;
        }
    }
}
