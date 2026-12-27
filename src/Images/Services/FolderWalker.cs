using System.IO;
using System.Security;

namespace Images.Services;

/// <summary>
/// The one recursive folder walk. It never goes through a link to a folder (a symbolic link, a
/// junction or a mount point), which is what keeps a link back to a parent from looping. It
/// lists everything else, including the folders and files a cloud provider manages. Windows
/// marks those as reparse points too, so a walk that skips every reparse point comes back
/// empty in OneDrive.
/// </summary>
public static class FolderWalker
{
    /// <summary>
    /// Every file under <paramref name="root"/>, one folder at a time. A folder that can't be read
    /// is handed to <paramref name="unreadable"/> and the walk carries on with the rest.
    /// </summary>
    public static IEnumerable<string> EnumerateFiles(string root, Action<string, Exception>? unreadable = null)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var folder = pending.Pop();

            string[] files = [];
            try
            {
                files = Directory.GetFiles(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                unreadable?.Invoke(folder, ex);
            }

            foreach (var file in files)
            {
                if (!IsLeftover(file))
                    yield return file;
            }

            try
            {
                foreach (var child in new DirectoryInfo(folder).EnumerateDirectories())
                {
                    if (!IsLink(child) && !IsSystemFolder(child.Name))
                        pending.Push(child.FullName);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                unreadable?.Invoke(folder, ex);
            }
        }
    }

    /// <summary>
    /// True for a symbolic link, a junction or a mount point. A cloud folder is a reparse point
    /// with no link target, so it isn't one.
    /// </summary>
    internal static bool IsLink(FileSystemInfo entry)
        => (entry.Attributes & FileAttributes.ReparsePoint) != 0 && entry.LinkTarget is not null;

    /// <summary>
    /// True for a "._photo.jpg" file. macOS writes one beside each file it copies to a card or a
    /// share. It holds Finder details, not a picture, whatever its extension says.
    /// </summary>
    internal static bool IsLeftover(string file)
        => Path.GetFileName(file.AsSpan()).StartsWith("._", StringComparison.Ordinal);

    // The Recycle Bin keeps deleted photos under $R names beside small $I records, and Windows
    // keeps restore points in System Volume Information. Synology and QNAP shares keep their
    // thumbnails (@eaDir, @__thumb), recycle bins (#recycle, @Recycle) and snapshots (#snapshot,
    // @Recently-Snapshot) beside the photos, full of copies. None of them is part of anyone's library.
    private static readonly HashSet<string> SystemFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "$RECYCLE.BIN",
        "System Volume Information",
        "@eaDir",
        "#recycle",
        "#snapshot",
        "@Recycle",
        "@Recently-Snapshot",
        "@__thumb",
    };

    /// <summary>True for a folder Windows or a NAS keeps for itself, which no walk goes into.</summary>
    internal static bool IsSystemFolder(string name) => SystemFolders.Contains(name);
}
