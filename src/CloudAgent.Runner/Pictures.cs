using CloudAgent.Contracts;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;

namespace CloudAgent.Runner;

/// <summary>Stores the pictures an agent shows, from its tools and from the Markdown of its texts, and names them in the entries.</summary>
internal sealed class Pictures(ApiClient api, Workspace workspace, RunnerSettings settings, ILogger<Pictures> logger)
{
    private const int MostPerText = 10;

    /// <summary>Returns the events to send, with only the pictures the API has stored.</summary>
    public async Task<IReadOnlyList<RunnerEvent>> ApplyAsync(
        IReadOnlyList<RunnerEvent> events,
        IReadOnlyDictionary<Guid, (string MediaType, byte[] Content)> pictures,
        CancellationToken ct)
    {
        var stored = new Dictionary<Guid, bool>();
        var result = new List<RunnerEvent>(events.Count);
        foreach (var entry in events)
        {
            try
            {
                result.Add(await ApplyAsync(entry, pictures, stored, ct));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "A picture is left out of an entry");
                result.Add(entry);
            }
        }
        return result;
    }

    private async Task<RunnerEvent> ApplyAsync(
        RunnerEvent entry,
        IReadOnlyDictionary<Guid, (string MediaType, byte[] Content)> pictures,
        Dictionary<Guid, bool> stored,
        CancellationToken ct)
    {
        switch (entry.Read())
        {
            case ToolCall { Pictures: { Count: > 0 } callPictures } call:
                var kept = await StoreAsync(callPictures, pictures, stored, ct);
                if (kept.Count == callPictures.Count)
                    return entry;
                var changed = call with { Pictures = kept.Count > 0 ? kept : null };
                return entry with { Data = changed.ToJson() };

            case AgentText text:
                var found = await TextPicturesAsync(text.Text, ct);
                if (found.Count == 0)
                    return entry;
                var said = text with { Pictures = found };
                return entry with { Data = said.ToJson() };

            default:
                return entry;
        }
    }

    /// <returns>Those the API has accepted.</returns>
    private async Task<List<Picture>> StoreAsync(
        IReadOnlyList<Picture> wanted,
        IReadOnlyDictionary<Guid, (string MediaType, byte[] Content)> pictures,
        Dictionary<Guid, bool> stored,
        CancellationToken ct)
    {
        var kept = new List<Picture>();
        foreach (var picture in wanted)
        {
            if (!stored.TryGetValue(picture.File, out var accepted))
            {
                accepted = !pictures.TryGetValue(picture.File, out var content)
                           || await api.StorePictureAsync(picture.File, content.MediaType, content.Content, ct);
                stored[picture.File] = accepted;
            }
            if (accepted)
                kept.Add(picture);
        }
        return kept;
    }

    private async Task<List<Picture>> TextPicturesAsync(string text, CancellationToken ct)
    {
        var found = new List<Picture>();
        if (string.IsNullOrEmpty(text))
            return found;
        var urls = Markdown.Parse(text).Descendants<LinkInline>()
            .Where(l => l.IsImage)
            .Select(l => l.Url)
            .OfType<string>()
            .Where(url => url.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Take(MostPerText);
        var files = new List<(string Url, string MediaType, byte[] Content)>();
        foreach (var url in urls)
        {
            ct.ThrowIfCancellationRequested();
            var path = PathOf(url);
            if (path is null || Images.TypeOf(path) is not { } mediaType)
                continue;
            using var file = workspace.Read(path);
            if (file is null)
                continue;
            var length = file.Length;
            if (length > Picture.MostBytes)
                continue;
            var content = new byte[(int)length];
            await file.ReadExactlyAsync(content, ct);
            files.Add((url, mediaType, content));
        }
        foreach (var (url, mediaType, content) in files)
        {
            ct.ThrowIfCancellationRequested();
            var id = Guid.NewGuid();
            if (!await api.StorePictureAsync(id, mediaType, content, ct))
                continue;
            found.Add(new Picture(id, url));
        }
        return found;
    }

    private string? PathOf(string url)
    {
        var path = url.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ? url["file://".Length..] : url;
        path = Uri.UnescapeDataString(path);
        if (path.Contains("://", StringComparison.Ordinal))
            return null;
        var root = $"{settings.Workspace}/";
        return path.StartsWith(root, StringComparison.Ordinal) ? path[root.Length..] : path;
    }
}
