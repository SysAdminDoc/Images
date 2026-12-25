using System.Collections.Concurrent;
using System.IO;
using ImageMagick;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <summary>
/// V140-184: the capture date and upright pixel size the date-taken and dimension sorts compare.
/// Reading them means opening each file's header, so it happens on a worker
/// (<see cref="Fill"/>) and the sort uses the file date, or "size unknown", until each is known.
/// A file kept online-only by a sync provider is never read for this (V140-150).
/// </summary>
public static class PhotoSortFacts
{
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(PhotoSortFacts));

    /// <summary>What the sorts know about one file. A size of zero means it couldn't be read.</summary>
    public readonly record struct Facts(DateTime? TakenUtc, int Width, int Height)
    {
        public long Pixels => (long)Width * Height;
    }

    private readonly record struct Entry(DateTime WrittenUtc, long Length, Facts Facts);

    private static readonly ConcurrentDictionary<string, Entry> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The reader's test seam.</summary>
    internal static Func<string, Facts> Reader { get; set; } = ReadFile;

    /// <summary>The facts read so far, without touching the disk.</summary>
    public static bool TryGet(string path, out Facts facts)
    {
        var found = Cache.TryGetValue(path, out var entry);
        facts = entry.Facts;
        return found;
    }

    /// <summary>True when <see cref="Fill"/> still has to read the file.</summary>
    public static bool IsMissing(string path) => !Cache.ContainsKey(path);

    /// <summary>
    /// Reads every file that isn't known yet or has changed since, two at a time. Returns how many
    /// it read; online-only files are left alone and stay unknown.
    /// </summary>
    public static int Fill(IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default)
    {
        var read = 0;
        try
        {
            Parallel.ForEach(
                paths,
                new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = cancellationToken },
                path =>
                {
                    if (CloudFileState.IsOnlineOnly(path))
                        return;

                    DateTime written;
                    long length;
                    try
                    {
                        var info = new FileInfo(path);
                        if (!info.Exists)
                            return;
                        (written, length) = (info.LastWriteTimeUtc, info.Length);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                    {
                        return;
                    }

                    if (Cache.TryGetValue(path, out var known) && known.WrittenUtc == written && known.Length == length)
                        return;

                    Cache[path] = new Entry(written, length, Reader(path));
                    Interlocked.Increment(ref read);
                });
        }
        catch (OperationCanceledException)
        {
        }

        return read;
    }

    internal static void Forget() => Cache.Clear();

    private static Facts ReadFile(string path)
    {
        var fromName = MetadataDate.FromFileName(path).Value?.UtcDateTime;
        if (SupportedImageFormats.RequiresGhostscript(path) || SupportedImageFormats.IsArchive(path) || BackgroundDecodePolicy.GetHeldType(path) is not null)
            return new Facts(fromName, 0, 0);

        try
        {
            using var header = MagickSafeReader.Ping(path, new MagickReadSettings { FrameIndex = 0, FrameCount = 1 });
            var (width, height) = MagickSafeReader.GetUprightSize(header);
            var taken = MetadataDate.FromExif(header.GetExifProfile()).Value?.UtcDateTime ?? fromName;
            return new Facts(taken, (int)Math.Min(width, int.MaxValue), (int)Math.Min(height, int.MaxValue));
        }
        catch (Exception ex) when (ex is MagickException or IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            Log.LogDebug(ex, "Could not read the sort facts of a {Extension} file", Path.GetExtension(path));
            return new Facts(fromName, 0, 0);
        }
    }
}
