using System.IO;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <summary>
/// Where sidecar tools leave the copies they convert a file to: one name per source path, size
/// and write time, so an edited source converts again, and old copies are pruned.
/// </summary>
internal static class ConvertedFileCache
{
    public static string PathFor(string directory, string sourcePath, string suffix)
    {
        var source = new FileInfo(sourcePath);
        var identity = $"{source.FullName.ToUpperInvariant()}|{source.Length}|{source.LastWriteTimeUtc.Ticks}";
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)))[..24].ToLowerInvariant();
        return Path.Combine(directory, key + suffix);
    }

    /// <summary>A unique unfinished name beside <paramref name="target"/> that keeps its suffix, since tools pick the writer by extension.</summary>
    public static string PartialFor(string target, string suffix)
    {
        var name = Path.GetFileName(target);
        var stem = name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? name[..^suffix.Length] : name;
        return Path.Combine(Path.GetDirectoryName(target)!, $"{stem}-{Guid.NewGuid():N}{suffix}");
    }

    public static void Prune(string directory, string pattern, TimeSpan lifetime, ILogger log)
    {
        try
        {
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles(pattern))
            {
                if (DateTime.UtcNow - file.LastWriteTimeUtc > lifetime)
                    TryDelete(file.FullName, log);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogDebug(ex, "Could not prune {Directory}", directory);
        }
    }

    public static void TryDelete(string path, ILogger log)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.LogDebug(ex, "Could not delete {Path}", path);
        }
    }
}
