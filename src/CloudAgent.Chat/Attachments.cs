using CloudAgent.Contracts;

namespace CloudAgent.Chat;

public enum AttachmentState { Uploading, Stored, Failed }

/// <param name="Problem">Why it failed.</param>
public sealed record Attachment(AttachedFile File, AttachmentState State, string? Problem = null);

/// <summary>Files that go with the next message. They are uploaded at once, so sending is quick.</summary>
public sealed class Attachments
{
    public IReadOnlyList<Attachment> List { get; private set; } = [];

    /// <summary>For the prompt, null without files. The same object until something changes.</summary>
    public IReadOnlyList<AttachedFile>? Files { get; private set; }

    /// <summary>Nothing is on its way, and nothing failed without anybody noticing.</summary>
    public bool IsReady => List.All(a => a.State == AttachmentState.Stored);

    /// <returns>Null when it is too large.</returns>
    public AttachedFile? Add(string name, string mediaType, long size)
    {
        var file = new AttachedFile(Guid.NewGuid(), name, mediaType, size);
        var fits = size <= AttachedFile.MostBytes;
        Set([.. List, fits ? new Attachment(file, AttachmentState.Uploading) : new Attachment(file, AttachmentState.Failed, "Larger than 25 MB")]);
        return fits ? file : null;
    }

    public void Finish(Guid file, bool isStored) => Set([.. List.Select(a => a.File.Id != file ? a
        : isStored ? a with { State = AttachmentState.Stored }
        : a with { State = AttachmentState.Failed, Problem = "Not uploaded, attach it again" })]);

    public void Remove(Guid file) => Set([.. List.Where(a => a.File.Id != file)]);

    public void Clear() => Set([]);

    private void Set(IReadOnlyList<Attachment> list) => (List, Files) = (list, list.Count > 0 ? [.. list.Select(a => a.File)] : null);
}
