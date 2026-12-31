using System.Collections.Concurrent;
using System.IO;

namespace Images.Services;

/// <summary>
/// Groups the gallery's photos into near-duplicate stacks on a worker (V140-269). The catalog's
/// hashes serve the photos it already knows. Other photos are read here, at most
/// <see cref="MaxReadPerBuild"/> of them, so a huge folder never becomes a long run of decodes.
/// Only photos with a capture time stack: a burst comes from a camera, and pictures saved without
/// one (screenshots, exports, scans) must not fold together because they look alike.
/// </summary>
public sealed class GalleryStackService
{
    /// <summary>Photos the catalog doesn't know that one build reads and hashes.</summary>
    public const int MaxReadPerBuild = 2_000;

    private const int CacheLimit = 20_000;

    // A photo read once is not read again while its size and time stay the same.
    private static readonly ConcurrentDictionary<string, CachedRecord> ReadCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly Func<string, IReadOnlyList<CatalogAssetRecord>> _catalogFolder;
    private readonly Func<string, CancellationToken, CatalogAssetRecord?>? _read;
    private readonly NearDuplicateStackService _stacks = new();

    public GalleryStackService()
        : this(CatalogFolder)
    {
    }

    internal GalleryStackService(
        Func<string, IReadOnlyList<CatalogAssetRecord>> catalogFolder,
        Func<string, CancellationToken, CatalogAssetRecord?>? read = null)
    {
        _catalogFolder = catalogFolder;
        _read = read;
    }

    public IReadOnlyList<NearDuplicateStack> Build(IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var known = new Dictionary<string, CatalogAssetRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in paths.Select(Path.GetDirectoryName).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var record in _catalogFolder(folder))
                known.TryAdd(record.SourcePath, record);
        }

        if (ReadCache.Count > CacheLimit)
            ReadCache.Clear();

        var records = new List<CatalogAssetRecord>(paths.Count);
        var pending = new List<(string Path, long Length, DateTimeOffset ModifiedUtc)>();
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!TryGetFileState(path, out var length, out var modifiedUtc))
                continue;

            if (known.TryGetValue(path, out var catalogued) && catalogued.PerceptualHash.HasValue &&
                catalogued.SizeBytes == length && catalogued.ModifiedUtc.ToUnixTimeSeconds() == modifiedUtc.ToUnixTimeSeconds())
            {
                records.Add(catalogued);
                continue;
            }

            if (ReadCache.TryGetValue(path, out var cached) && cached.Length == length && cached.ModifiedUtc == modifiedUtc)
            {
                if (cached.Record is not null)
                    records.Add(cached.Record);
                continue;
            }

            if (pending.Count < MaxReadPerBuild)
                pending.Add((path, length, modifiedUtc));
        }

        foreach (var batch in pending.Chunk(DecodeHostProtocol.MaxBatch))
        {
            var facts = _read is null
                ? ViewDecoder.ReadBatch(batch.Select(item => new BrowseFile(item.Path, BrowseRead.Stack)).ToArray(), cancellationToken)
                : null;
            for (var i = 0; i < batch.Length; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (path, length, modifiedUtc) = batch[i];
                var record = _read is null ? ReadRecord(path, facts![i]) : _read(path, cancellationToken);
                ReadCache[path] = new CachedRecord(length, modifiedUtc, record);
                if (record is not null)
                    records.Add(record);
            }
        }

        return _stacks.Build(records.Where(record => record.ExifFacts.CapturedUtc.HasValue), limit: 10_000);
    }

    /// <summary>
    /// What stacking needs from a photo the catalog doesn't know: its size, capture time and
    /// perceptual hash. Files still in the cloud and documents are left alone, and a photo with no
    /// capture time is never decoded, since it can't stack.
    /// </summary>
    private static CatalogAssetRecord? ReadRecord(string path, BrowseFacts facts)
    {
        if (facts.Header is not { } header || header.Exif.CapturedUtc is null || facts.PerceptualHash is not { } hash)
            return null;

        try
        {
            var info = new FileInfo(path);
            var (width, height) = header.UprightSize;

            return new CatalogAssetRecord(
                SourcePath: path,
                // Each file stands for itself; the catalog's content hash isn't needed to stack.
                Fingerprint: path,
                SizeBytes: info.Length,
                CreatedUtc: new DateTimeOffset(info.CreationTimeUtc),
                ModifiedUtc: new DateTimeOffset(info.LastWriteTimeUtc),
                Width: width,
                Height: height,
                Format: Path.GetExtension(path).TrimStart('.').ToUpperInvariant(),
                Codec: header.Format.ToString(),
                Rating: null,
                Tags: [],
                SidecarPath: null,
                SidecarModifiedUtc: null,
                ScannedUtc: DateTimeOffset.UtcNow,
                Exif: header.Exif,
                PerceptualHash: hash);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                       InvalidOperationException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool TryGetFileState(string path, out long length, out DateTimeOffset modifiedUtc)
    {
        try
        {
            var info = new FileInfo(path);
            if (info.Exists && info.Length > 0)
            {
                length = info.Length;
                modifiedUtc = new DateTimeOffset(info.LastWriteTimeUtc);
                return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }

        length = 0;
        modifiedUtc = default;
        return false;
    }

    // Never creates a catalog; reads the one that's there.
    private static IReadOnlyList<CatalogAssetRecord> CatalogFolder(string folder)
    {
        var path = CatalogService.DefaultCatalogPath;
        return path is not null && File.Exists(path)
            ? new CatalogService(path).QueryByFolder(folder, 50_000).Assets
            : [];
    }

    private sealed record CachedRecord(long Length, DateTimeOffset ModifiedUtc, CatalogAssetRecord? Record);
}
