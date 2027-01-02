using System.IO;
using System.Xml.Linq;

namespace Images.Services;

/// <summary>
/// Atomic XMP sidecar writes. Every sidecar writer loads an existing sidecar
/// and rewrites it (Picasa import merges into digiKam/Lightroom-authored
/// packets), so a crash mid-write must never truncate the user's original.
/// Writes go to a sibling temp file, then swap into place.
/// </summary>
internal static class SidecarWriter
{
    private static readonly object SwapGate = new();

    // V140-381: each sidecar Images wrote this session, with the write time it left (null while
    // the write is under way), so the catalog watcher can tell its own changes from another
    // program's.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime?> OwnWrites =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Whether <paramref name="sidecarPath"/> is as Images last wrote it, or is being written by
    /// Images now. A later write by another program moves its time and makes this false.
    /// </summary>
    internal static bool IsOwnWrite(string sidecarPath)
    {
        try
        {
            var key = Path.GetFullPath(sidecarPath);
            if (!OwnWrites.TryGetValue(key, out var written))
                return false;
            return written is not { } time || File.GetLastWriteTimeUtc(key) == time;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    public static void SaveAtomically(XDocument document, string sidecarPath, SaveOptions options = SaveOptions.None)
    {
        ArgumentNullException.ThrowIfNull(document);
        Swap(sidecarPath, tempPath => document.Save(tempPath, options));
    }

    /// <summary>Writes exact bytes back, such as a sidecar as it was before an action being undone.</summary>
    public static void SaveAtomically(byte[] content, string sidecarPath)
    {
        ArgumentNullException.ThrowIfNull(content);
        Swap(sidecarPath, tempPath => File.WriteAllBytes(tempPath, content));
    }

    private static void Swap(string sidecarPath, Action<string> writeTemp)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sidecarPath);

        var directory = Path.GetDirectoryName(sidecarPath);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var tempPath = sidecarPath + $".{Guid.NewGuid():N}.images-tmp";
        var key = Path.GetFullPath(sidecarPath);
        OwnWrites[key] = null;
        var written = false;
        try
        {
            writeTemp(tempPath);

            lock (SwapGate)
                AtomicFileReplace.Replace(tempPath, sidecarPath);
            OwnWrites[key] = File.GetLastWriteTimeUtc(key);
            written = true;
        }
        finally
        {
            if (!written)
                OwnWrites.TryRemove(key, out _);
            TryDeleteFile(tempPath);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup only. The original sidecar remains intact.
        }
    }
}
