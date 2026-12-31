using System.Collections.Concurrent;
using System.IO;

namespace Images.Services;

/// <summary>
/// V140-184: the capture date and upright pixel size the date-taken and dimension sorts compare.
/// Reading them means opening each file's header, so it happens on a worker
/// (<see cref="Fill"/>) and the sort uses the file date, or "size unknown", until each is known.
/// A file kept online-only by a sync provider is never read for this (V140-150).
/// </summary>
public static class PhotoSortFacts
{
    /// <summary>
    /// What the sorts know about one file. A size of zero means it couldn't be read. The capture
    /// date comes from the file's EXIF only; a date in its name, as screenshots carry, is kept apart
    /// for the Date sort, so Date taken puts those files with the undated ones (V140-360).
    /// </summary>
    public readonly record struct Facts(DateTime? TakenUtc, int Width, int Height, DateTime? NameDateUtc = null)
    {
        public long Pixels => (long)Width * Height;
    }

    private readonly record struct Entry(DateTime WrittenUtc, long Length, Facts Facts);

    private static readonly ConcurrentDictionary<string, Entry> Cache = new(StringComparer.OrdinalIgnoreCase);

    // V140-345: the earlier of each file's created and modified dates, from the stat Fill makes
    // anyway, so the Date sort doesn't stat every file again on the UI thread at each pass.
    private static readonly ConcurrentDictionary<string, DateTime> FileDates = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The facts read so far, without touching the disk.</summary>
    public static bool TryGet(string path, out Facts facts)
    {
        var found = Cache.TryGetValue(path, out var entry);
        facts = entry.Facts;
        return found;
    }

    /// <summary>
    /// The earlier of the file's created and modified dates as <see cref="Fill"/> last saw them,
    /// online-only files included, without touching the disk.
    /// </summary>
    public static bool TryGetFileDate(string path, out DateTime fileDateUtc)
        => FileDates.TryGetValue(path, out fileDateUtc);

    /// <summary>True when <see cref="Fill"/> still has to read the file.</summary>
    public static bool IsMissing(string path) => !Cache.ContainsKey(path);

    /// <summary>
    /// Reads every file that isn't known yet or has changed since, two batches at a time. Returns how many
    /// it read; online-only files are left alone and stay unknown.
    /// </summary>
    public static int Fill(IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default)
    {
        var read = 0;
        var options = new ParallelOptions { MaxDegreeOfParallelism = 2, CancellationToken = cancellationToken };
        try
        {
            // Every file's dates first, which takes a moment, so the Date sort has them all long
            // before the headers are read. A stat reads no file data, so an online-only file isn't
            // downloaded by it.
            var seen = new ConcurrentDictionary<string, (DateTime Written, long Length)>(StringComparer.OrdinalIgnoreCase);
            Parallel.ForEach(paths, options, path =>
            {
                try
                {
                    var info = new FileInfo(path);
                    if (!info.Exists)
                        return;
                    var (written, created) = (info.LastWriteTimeUtc, info.CreationTimeUtc);
                    FileDates[path] = created < written ? created : written;
                    seen[path] = (written, info.Length);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
                {
                }
            });

            var pending = seen.Where(pair =>
                (!Cache.TryGetValue(pair.Key, out var known) || known.WrittenUtc != pair.Value.Written || known.Length != pair.Value.Length)
                && !CloudFileState.IsOnlineOnly(pair.Key));
            Parallel.ForEach(pending.Chunk(DecodeHostProtocol.MaxBatch), options, batch =>
            {
                var headers = ViewDecoder.ReadBatch(batch.Select(pair => new BrowseFile(pair.Key)).ToArray(), cancellationToken);
                for (var i = 0; i < batch.Length; i++)
                {
                    var (path, stat) = batch[i];
                    var header = headers[i].Header;
                    var (width, height) = header?.UprightSize ?? (0, 0);
                    var facts = new Facts(header?.Exif.CapturedUtc?.UtcDateTime, width, height, MetadataDate.FromFileName(path).Value?.UtcDateTime);
                    Cache[path] = new Entry(stat.Written, stat.Length, facts);
                    Interlocked.Increment(ref read);
                }
            });
        }
        catch (OperationCanceledException)
        {
        }

        return read;
    }

    internal static void Forget()
    {
        Cache.Clear();
        FileDates.Clear();
    }
}
