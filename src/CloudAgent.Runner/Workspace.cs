using System.IO.Compression;
using System.Runtime.InteropServices;
using CloudAgent.Contracts;
using Microsoft.Win32.SafeHandles;

namespace CloudAgent.Runner;

/// <summary>
/// Reads and writes the workspace for people. The agent can put links anywhere and change them at any time, so a path says nothing:
/// everything is opened first, and then the system is asked where that really is.
/// </summary>
internal sealed class Workspace(RunnerSettings settings)
{
    private const int MostItems = 1000;
    // The error numbers of Linux.
    private const int FileExists = 17;
    private const int IsDirectory = 21;
    private const int NoSpace = 28;

    /// <returns>Null when there is no such folder inside the workspace.</returns>
    public Folder? List(string path)
    {
        using var folder = Open(path);
        if (folder is null || !IsFolder(folder))
            return null;

        var items = new DirectoryInfo(PathOf(folder)).EnumerateFileSystemInfos()
            .Select(i => new FolderItem(i.Name, i is DirectoryInfo, i is FileInfo { LinkTarget: null } file ? file.Length : 0, i.LastWriteTimeUtc))
            .OrderByDescending(i => i.IsFolder).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var drive = new DriveInfo(settings.Drive);
        return new Folder(items.Count > MostItems ? items[..MostItems] : items, new DriveSpace(drive.TotalSize - drive.AvailableFreeSpace, drive.TotalSize),
            items.Count > MostItems ? true : null);
    }

    /// <returns>Null when there is no such file inside the workspace.</returns>
    public FileStream? Read(string path)
    {
        var file = Open(path);
        if (file is not null && !IsFolder(file))
        {
            var stream = new FileStream(file, FileAccess.Read);
            // Not a pipe or a device.
            if (stream.CanSeek)
                return stream;
        }
        file?.Dispose();
        return null;
    }

    public bool IsFolder(string path)
    {
        using var folder = Open(path);
        return folder is not null && IsFolder(folder);
    }

    /// <summary>Takes a file into a folder that is there.</summary>
    /// <param name="size">As announced. What really arrives is checked by the server.</param>
    public async Task<Stored> WriteAsync(string path, bool replace, long size, Stream content, CancellationToken ct)
    {
        var cut = path.LastIndexOf('/') + 1;
        var name = path[cut..];
        using var folder = Open(path[..cut]);
        if (folder is null || !IsFolder(folder) || name.Contains('\0') || name is "" or "." or "..")
            return Stored.NoFolder;
        var target = $"{PathOf(folder)}/{name}";
        if (!replace && Path.Exists(target))
            return Stored.Exists;
        if (size > new DriveInfo(settings.Drive).AvailableFreeSpace)
            return Stored.DriveFull;

        var half = Path.Combine(Directory.CreateDirectory(settings.Uploads).FullName, $"{Guid.NewGuid():N}");
        try
        {
            await using (var file = new FileStream(half, FileMode.CreateNew, FileAccess.Write))
                await content.CopyToAsync(file, ct);
            File.Move(half, target, replace);
            return Stored.Done;
        }
        catch (Exception ex) when (ex is FileNotFoundException or UnauthorizedAccessException)
        {
            // The folder was deleted in the meantime, or belongs to root.
            return Stored.NoFolder;
        }
        catch (IOException ex) when (ex.HResult is FileExists or IsDirectory)
        {
            return Stored.Exists;
        }
        catch (IOException ex) when (ex.HResult == NoSpace)
        {
            return Stored.DriveFull;
        }
        finally
        {
            File.Delete(half);
        }
    }

    /// <summary>Links are left out: what they point to is either in the archive already, or not in the workspace.</summary>
    public async Task ZipAsync(string path, Stream output, CancellationToken ct)
    {
        await using var zip = await ZipArchive.CreateAsync(output, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: null, ct);
        await AddAsync(path, "");

        async Task AddAsync(string from, string to)
        {
            List<FileSystemInfo> items;
            using (var folder = Open(from))
            {
                if (folder is null || !IsFolder(folder))
                    return;
                items = [.. new DirectoryInfo(PathOf(folder)).EnumerateFileSystemInfos().Where(i => i.LinkTarget is null)];
            }
            if (items.Count == 0 && to.Length > 0)
                zip.CreateEntry(to);
            foreach (var item in items)
            {
                ct.ThrowIfCancellationRequested();
                // On Windows a backslash would lead to another folder.
                var name = item.Name.Replace('\\', '_');
                if (item is DirectoryInfo)
                {
                    await AddAsync($"{from}/{item.Name}", $"{to}{name}/");
                    continue;
                }
                await using var file = Read($"{from}/{item.Name}");
                if (file is null)
                    continue;
                var entry = zip.CreateEntry(to + name, CompressionLevel.Fastest);
                await using var content = await entry.OpenAsync(ct);
                await file.CopyToAsync(content, ct);
            }
        }
    }

    /// <returns>In percent.</returns>
    public int DriveUsed()
    {
        var drive = new DriveInfo(settings.Drive);
        return (int)(100 - 100.0 * drive.AvailableFreeSpace / drive.TotalSize);
    }

    /// <returns>Null when it isn't there, can't be read, or is somewhere else.</returns>
    private SafeFileHandle? Open(string path)
    {
        var handle = OpenAny($"{settings.Workspace}/{path}");
        if (handle is null)
            return null;
        // Nobody can replace the drive, but the agent could replace the folder of the workspace.
        using var drive = OpenAny(settings.Drive);
        var root = $"{RealPathOf(drive!)}/workspace";
        var real = RealPathOf(handle);
        if (real == root || real.StartsWith($"{root}/", StringComparison.Ordinal))
            return handle;
        handle.Dispose();
        return null;
    }

    private static SafeFileHandle? OpenAny(string path)
    {
        // Only for reading, because nothing says otherwise. Without waiting: opening a pipe would block until somebody writes into it.
        const int dontWait = 0x800, closeOnExec = 0x80000;
        if (path.Contains('\0'))
            return null;
        var handle = open(path, dontWait | closeOnExec);
        return handle < 0 ? null : new SafeFileHandle(handle, ownsHandle: true);
    }

    private static bool IsFolder(SafeFileHandle handle) => File.GetAttributes(handle).HasFlag(FileAttributes.Directory);

    private static string RealPathOf(SafeFileHandle handle) => File.ResolveLinkTarget(PathOf(handle), returnFinalTarget: false)!.FullName;

    /// <summary>Always leads to what is open, whatever happens to its old path.</summary>
    private static string PathOf(SafeFileHandle handle) => $"/proc/self/fd/{handle.DangerousGetHandle()}";

    [DllImport("libc", SetLastError = true)]
    private static extern int open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);
}

/// <summary>What became of a file that was written into the workspace.</summary>
internal enum Stored
{
    Done,
    NoFolder,
    Exists,
    DriveFull
}
