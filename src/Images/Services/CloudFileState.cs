using System.Collections.Concurrent;
using System.IO;
using System.Security;
using Images.Localization;

namespace Images.Services;

/// <summary>
/// Whether a file's bytes are on this PC (V140-150). OneDrive, Dropbox, iCloud Drive and other
/// sync providers keep an online-only file as a placeholder, and reading it downloads it. Work
/// Images starts on its own (preload, thumbnails, scans, indexing) asks here first and leaves such
/// a file in the cloud. Opening one by hand still downloads it, as it does in Explorer.
/// </summary>
public static class CloudFileState
{
    /// <summary>FILE_ATTRIBUTE_RECALL_ON_DATA_ACCESS: reading the file's data fetches it from the provider.</summary>
    internal const FileAttributes RecallOnDataAccess = (FileAttributes)0x00400000;

    /// <summary>FILE_ATTRIBUTE_RECALL_ON_OPEN: opening the file at all fetches it.</summary>
    internal const FileAttributes RecallOnOpen = (FileAttributes)0x00040000;

    private const FileAttributes NotLocal = RecallOnDataAccess | RecallOnOpen | FileAttributes.Offline;

    // Attributes tests report for a path in place of the real ones.
    private static readonly ConcurrentDictionary<string, FileAttributes> Pretended = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// True when reading the file would download it. Only its attributes are read, never its data.
    /// A file that can't be asked counts as local.
    /// </summary>
    public static bool IsOnlineOnly(string? path)
        => !string.IsNullOrEmpty(path) && ReadAttributes(path) is { } attributes && IsOnlineOnly(attributes);

    internal static bool IsOnlineOnly(FileAttributes attributes) => (attributes & NotLocal) != 0;

    /// <summary>"3 online-only files were left in the cloud.", or an empty string for none.</summary>
    public static string LeftInCloudNote(int count)
        => count switch
        {
            <= 0 => "",
            1 => Strings.CloudFilesLeftOne,
            _ => Strings.Format(nameof(Strings.CloudFilesLeftManyFormat), count),
        };

    /// <summary>A scan's summary with that note after it when the scan left files in the cloud.</summary>
    public static string WithNote(string summary, int leftInCloud)
        => leftInCloud <= 0 ? summary : summary + " " + LeftInCloudNote(leftInCloud);

    /// <summary>
    /// The attribute reader's test seam: <paramref name="path"/> reads as having these attributes
    /// until the returned object is disposed. Each test names its own paths, so tests running side
    /// by side don't disturb each other.
    /// </summary>
    internal static IDisposable Pretend(string path, FileAttributes attributes)
    {
        Pretended[path] = attributes;
        return new Pretense(path);
    }

    private static FileAttributes? ReadAttributes(string path)
    {
        if (!Pretended.IsEmpty && Pretended.TryGetValue(path, out var pretended))
            return pretended;

        try
        {
            return File.GetAttributes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private sealed class Pretense(string path) : IDisposable
    {
        public void Dispose() => Pretended.TryRemove(path, out _);
    }
}
