using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media.Imaging;
using ImageMagick;
using Microsoft.Extensions.Logging;

namespace Images.Services;

public sealed record TileKey(int Level, int Column, int Row);

/// <summary>
/// A picture shown as tiles, level 0 being 1 x 1 and <see cref="MaxLevel"/> full size. Tiles come
/// from a WebP cache built once, or, when <see cref="SlideVendor"/> is set, from the decode host
/// reading a whole-slide image region by region; such a pyramid has nothing on disk and starts at
/// <see cref="MinLevel"/>, the coarsest level the slide's stored levels can serve.
/// <see cref="SlideImages"/> names the slide's associated images, if it has any.
/// <see cref="ToneMapKey"/> records how the source was brought into SDR (the curve's operator, or
/// the OpenColorIO view and display), or "none" when it needed no mapping.
/// </summary>
public sealed record TilePyramidInfo(
    string SourcePath,
    string CacheDirectory,
    int SourceWidth,
    int SourceHeight,
    int TileSize,
    int Overlap,
    int MaxLevel,
    int TotalTiles,
    bool ToneMappedToSdr = false,
    int MinLevel = 0,
    string? SlideVendor = null,
    IReadOnlyList<string>? SlideImages = null,
    string? ToneMapKey = null)
{
    public bool IsWholeSlide => SlideVendor is not null;
}

/// <summary>A tile for the canvas, or why it couldn't be read; an error tile is drawn in its place.</summary>
public sealed record TileLoadResult(BitmapSource? Bitmap, string? Error = null)
{
    public bool Failed => Error is not null;
}

public sealed record TileCacheHealth(
    bool Available,
    string? CacheRoot,
    int PyramidCount,
    long TotalBytes,
    long CapBytes,
    DateTime? OldestPyramidUtc);

public enum ImagePreflightStatus
{
    Small,
    Large,
    Rejected,
    Unknown,
}

public sealed record ImagePreflightResult(
    ImagePreflightStatus Status,
    uint? PixelWidth = null,
    uint? PixelHeight = null,
    string? Detail = null,
    bool DecoderStopped = false);

public static class TileService
{
    public const int DefaultTileSize = 256;
    public const int DefaultOverlap = 1;

    /// <summary>The tone-map key of a pyramid whose source needed no mapping, which any setting can reuse.</summary>
    internal const string NotToneMapped = "none";
    private static volatile bool _streamTiffs;

    /// <summary>
    /// "Build huge TIFF tiles a band at a time" (off by default): a TIFF that needs a pyramid is read
    /// band by band with Windows' decoder instead of decoded whole, when Windows can read it.
    /// </summary>
    public static bool StreamTiffs
    {
        get => _streamTiffs;
        set => _streamTiffs = value;
    }
    public const long LargeImageThresholdBytes = 256 * 1024 * 1024;
    public const int LargeImageThresholdPixels = 50_000_000;
    public const long DefaultCapBytes = 1024L * 1024 * 1024; // 1 GB
    public const int MaxAgeDays = 30;

    private static readonly Microsoft.Extensions.Logging.ILogger _log =
        Log.Get("Images.TileService");
    // Ref-counted per-cache build gate. Evicting the entry when the last waiter leaves keeps the
    // map from growing for the process lifetime as a session browses many huge images, without the
    // remove-from-dictionary race a naive delete would introduce (a new caller would otherwise
    // create a fresh lock object while a build still held the old one). Acquire/release bookkeeping
    // runs under BuildLockRegistryGate so the count and the map stay consistent.
    private sealed class BuildGate
    {
        public int Waiters;
    }

    private static readonly Dictionary<string, BuildGate> BuildLocks = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object BuildLockRegistryGate = new();

    internal static int BuildLockCountForTests
    {
        get { lock (BuildLockRegistryGate) return BuildLocks.Count; }
    }

    private static BuildGate AcquireBuildGate(string cacheDir)
    {
        lock (BuildLockRegistryGate)
        {
            if (!BuildLocks.TryGetValue(cacheDir, out var gate))
            {
                gate = new BuildGate();
                BuildLocks[cacheDir] = gate;
            }

            gate.Waiters++;
            return gate;
        }
    }

    private static void ReleaseBuildGate(string cacheDir, BuildGate gate)
    {
        lock (BuildLockRegistryGate)
        {
            if (--gate.Waiters <= 0)
                BuildLocks.Remove(cacheDir);
        }
    }
    private static readonly ConcurrentDictionary<string, byte> ProtectedCacheDirs = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, byte> BuildingCacheDirs = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Classifies an untrusted raster before any full-frame decoder is allowed to read it.
    /// Rejected and unknown inputs must fail closed at the caller instead of falling through to
    /// the managed byte[]/WIC path, where a malformed dimension header could force an unbounded
    /// allocation.
    /// </summary>
    public static ImagePreflightResult Preflight(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists)
                return new ImagePreflightResult(ImagePreflightStatus.Unknown, Detail: "The source file does not exist.");

            // V140-139: the header is read in the decode host, like the picture itself.
            return Preflight(file.Length, () =>
            {
                var header = ViewDecoder.Ping(path, null, Path.GetExtension(path));
                return ((uint)Math.Max(0, header.Width), (uint)Math.Max(0, header.Height));
            });
        }
        // V140-300: a decode host that refused goes up as it is, so the user is told why.
        catch (Exception ex) when (ex is (IOException and not DecodeHostRefusedException) or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        {
            _log.LogWarning(ex, "image-preflight: could not inspect {Path}", path);
            return new ImagePreflightResult(ImagePreflightStatus.Unknown, Detail: "The source could not be inspected safely.");
        }
    }

    internal static ImagePreflightResult Preflight(
        long fileSize,
        Func<(uint Width, uint Height)> dimensionProbe)
    {
        if (fileSize <= 0)
            return new ImagePreflightResult(ImagePreflightStatus.Rejected, Detail: "The source is empty.");

        // Match ImageLoader's memory-map boundary: a file exactly at the threshold is already
        // large enough that it must never enter the managed byte[] path.
        if (fileSize >= LargeImageThresholdBytes)
            return new ImagePreflightResult(ImagePreflightStatus.Large);

        try
        {
            var (width, height) = dimensionProbe();
            if (width == 0 || height == 0)
                return new ImagePreflightResult(ImagePreflightStatus.Rejected, width, height, "The image reports invalid dimensions.");

            var pixels = (ulong)width * height;
            var status = pixels >= (ulong)LargeImageThresholdPixels
                ? ImagePreflightStatus.Large
                : ImagePreflightStatus.Small;
            return new ImagePreflightResult(status, width, height);
        }
        catch (DecodeHostException ex) when (ex.ChildStopped)
        {
            _log.LogWarning(ex, "image-preflight: the decoder stopped while reading the dimension header");
            return new ImagePreflightResult(ImagePreflightStatus.Rejected, Detail: ex.Message, DecoderStopped: true);
        }
        catch (Exception ex) when (ex is MagickException or NotSupportedException or InvalidOperationException or DecodeHostException)
        {
            _log.LogDebug(ex, "image-preflight: decoder rejected the dimension header");
            return new ImagePreflightResult(ImagePreflightStatus.Rejected, Detail: "The image dimensions could not be decoded.");
        }
        catch (Exception ex) when (ex is (IOException and not DecodeHostRefusedException) or UnauthorizedAccessException or System.Security.SecurityException)
        {
            _log.LogWarning(ex, "image-preflight: dimension probe did not complete");
            return new ImagePreflightResult(ImagePreflightStatus.Unknown, Detail: "The dimension probe did not complete safely.");
        }
    }

    public static TilePyramidInfo BuildPyramid(
        string sourcePath,
        string? cacheRoot = null,
        int tileSize = DefaultTileSize,
        int overlap = DefaultOverlap,
        int pageIndex = 0,
        CancellationToken cancellationToken = default)
    {
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException("Source image not found.", sourcePath);

        cacheRoot ??= GetDefaultCacheRoot();
        var sourceKey = ComputeSourceKey(sourcePath, pageIndex);
        var cacheDir = Path.Combine(cacheRoot, sourceKey);
        var fullCacheDir = Path.GetFullPath(cacheDir);
        ProtectCacheDirectory(fullCacheDir);

        var infoPath = Path.Combine(cacheDir, "pyramid.json");
        if (TryReadReusablePyramidInfo(infoPath, sourcePath) is { } existing)
            return existing;

        var buildLock = AcquireBuildGate(cacheDir);
        try
        {
        lock (buildLock)
        {
            if (TryReadReusablePyramidInfo(infoPath, sourcePath) is { } existingInsideLock)
                return existingInsideLock;

            Directory.CreateDirectory(cacheDir);
            BuildingCacheDirs[fullCacheDir] = 0;

            try
            {
                CodecRuntime.Configure();
                if (StreamTiffs && Path.GetExtension(sourcePath).ToLowerInvariant() is ".tif" or ".tiff" &&
                    StreamedTiffPyramid.TryBuild(sourcePath, cacheDir, tileSize, overlap, pageIndex, cancellationToken) is { } built)
                {
                    // The band reader converts to 8 bits itself, so no tone-map setting changes it.
                    var streamed = built with { ToneMapKey = NotToneMapped };
                    WritePyramidInfo(infoPath, streamed);
                    TouchCacheDirectory(cacheDir);
                    Task.Run(EvictIfOverCap);
                    return streamed;
                }

                var pool = ChosenPyramidPool.Value is { } choice ? choice.Pool : DecodeHostPool.PyramidDefault;
                var (width, height, maxLevel, totalTiles, toneMapped) = pool is null
                    ? CutHere(sourcePath, cacheDir, tileSize, overlap, pageIndex, cancellationToken)
                    : CutInHost(pool, sourcePath, cacheDir, tileSize, overlap, pageIndex, cancellationToken);

                var info = new TilePyramidInfo(
                    SourcePath: sourcePath,
                    CacheDirectory: cacheDir,
                    SourceWidth: width,
                    SourceHeight: height,
                    TileSize: tileSize,
                    Overlap: overlap,
                    MaxLevel: maxLevel,
                    TotalTiles: totalTiles,
                    ToneMappedToSdr: toneMapped,
                    ToneMapKey: toneMapped ? ToneMapKeyFor(Path.GetExtension(sourcePath)) : NotToneMapped);

                WritePyramidInfo(infoPath, info);
                TouchCacheDirectory(cacheDir);
                Task.Run(EvictIfOverCap);
                return info;
            }
            catch
            {
                UnprotectCacheDirectory(fullCacheDir);
                TryDeleteCacheDirectory(cacheDir);
                throw;
            }
            finally
            {
                BuildingCacheDirs.TryRemove(fullCacheDir, out _);
            }
        }
        }
        finally
        {
            ReleaseBuildGate(cacheDir, buildLock);
        }
    }

    private sealed record PoolChoice(DecodeHostPool? Pool);
    private static readonly AsyncLocal<PoolChoice?> ChosenPyramidPool = new();

    /// <summary>For tests: pyramids are cut in <paramref name="pool"/>, or in this process with null, until disposed.</summary>
    internal static IDisposable UsePyramidPool(DecodeHostPool? pool)
    {
        var previous = ChosenPyramidPool.Value;
        ChosenPyramidPool.Value = new PoolChoice(pool);
        return new RestorePool(() => ChosenPyramidPool.Value = previous);
    }

    private sealed class RestorePool(Action restore) : IDisposable
    {
        public void Dispose() => restore();
    }

    /// <summary>The level at which a picture is drawn full size, level 0 being one pixel.</summary>
    internal static int MaxLevelFor(int width, int height)
        => (int)Math.Ceiling(Math.Log2(Math.Max(width, height)));

    /// <summary>
    /// Cuts <paramref name="source"/> into the tiles of every level, full size first, and hands each
    /// one to <paramref name="onTile"/>. Returns the tile count. The decode host and the in-process
    /// build share this, so both cut the same tiles.
    /// </summary>
    internal static int CutTiles(MagickImage source, int tileSize, int overlap, Action<TileKey, MagickImage> onTile, CancellationToken cancellationToken)
    {
        var width = (int)source.Width;
        var height = (int)source.Height;
        var maxLevel = MaxLevelFor(width, height);
        var shape = new TilePyramidInfo("", "", width, height, tileSize, overlap, maxLevel, 0);
        var totalTiles = 0;
        for (var level = maxLevel; level >= 0; level--)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (levelWidth, levelHeight) = GetLevelPixelSize(shape, level);
            using var levelImage = (MagickImage)source.Clone();
            levelImage.Resize(new MagickGeometry((uint)levelWidth, (uint)levelHeight) { IgnoreAspectRatio = true });

            var (columns, rows) = GetLevelDimensions(shape, level);
            for (var row = 0; row < rows; row++)
            {
                for (var column = 0; column < columns; column++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var key = new TileKey(level, column, row);
                    var bounds = GetTileBounds(shape, key);
                    if (bounds.Width <= 0 || bounds.Height <= 0)
                        continue;

                    using var tile = (MagickImage)levelImage.Clone();
                    tile.Crop(new MagickGeometry(bounds.X, bounds.Y, (uint)bounds.Width, (uint)bounds.Height));
                    tile.ResetPage();
                    onTile(key, tile);
                    totalTiles++;
                }
            }
        }

        return totalTiles;
    }

    private static (int Width, int Height, int MaxLevel, int Tiles, bool ToneMapped) CutHere(
        string sourcePath, string cacheDir, int tileSize, int overlap, int pageIndex, CancellationToken cancellationToken)
    {
        using var source = MagickSafeReader.Read(
            sourcePath,
            new MagickReadSettings { FrameIndex = (uint)Math.Max(0, pageIndex), FrameCount = 1 });
        var toneMapped = ToneMapService.ApplyIfNeeded(
            source, Path.GetExtension(sourcePath), ImageLoader.HdrToneMap, pngColor: PngColorChunks.ForFile(sourcePath));
        var tiles = CutTiles(source, tileSize, overlap, (key, tile) =>
        {
            tile.Quality = 80;
            tile.Write(TileFilePath(cacheDir, key), MagickFormat.WebP);
        }, cancellationToken);
        return ((int)source.Width, (int)source.Height, MaxLevelFor((int)source.Width, (int)source.Height), tiles, toneMapped);
    }

    /// <summary>
    /// V140-139: the decode host reads and cuts the picture and sends each tile's pixels, and the
    /// viewer encodes and writes them. Tiles cross as plain pixels, so a decoder that misbehaves can't
    /// hand the viewer a crafted WebP. A child that stops part way throws
    /// <see cref="DecodeHostException"/>, and the caller removes the half-built cache.
    /// </summary>
    private static (int Width, int Height, int MaxLevel, int Tiles, bool ToneMapped) CutInHost(
        DecodeHostPool pool, string sourcePath, string cacheDir, int tileSize, int overlap, int pageIndex, CancellationToken cancellationToken)
    {
        PyramidLayout? layout = null;
        int tiles;
        try
        {
            tiles = pool.CutPyramid(sourcePath, pageIndex, tileSize, overlap, ImageLoader.HdrToneMap,
                shape => layout = shape,
                (key, pixels) =>
                {
                    using var tile = new MagickImage(pixels.Bgra, new PixelReadSettings((uint)pixels.Width, (uint)pixels.Height, StorageType.Char, PixelMapping.BGRA));
                    if (tile.IsOpaque)
                        tile.Alpha(AlphaAction.Off);
                    tile.Quality = 80;
                    tile.Write(TileFilePath(cacheDir, key), MagickFormat.WebP);
                },
                cancellationToken);
        }
        // A child that started and refused (DecodeHostRefusedException, V140-300) isn't caught, so
        // the picture is never cut here behind its back.
        catch (DecodeHostUnavailableException ex)
        {
            _log.LogWarning(ex, "tile-pyramid: the decode host could not start, so {Path} is cut here", sourcePath);
            return CutHere(sourcePath, cacheDir, tileSize, overlap, pageIndex, cancellationToken);
        }

        var built = layout ?? throw new DecodeHostException("The decoder sent no tile layout.");
        return (built.Width, built.Height, built.MaxLevel, tiles, built.ToneMapped);
    }

    private static string TileFilePath(string cacheDir, TileKey key)
    {
        var levelDir = Path.Combine(cacheDir, key.Level.ToString());
        Directory.CreateDirectory(levelDir);
        return Path.Combine(levelDir, $"{key.Column}_{key.Row}.webp");
    }

    public static string? GetTilePath(TilePyramidInfo pyramid, TileKey key)
    {
        var tilePath = Path.Combine(
            pyramid.CacheDirectory,
            key.Level.ToString(),
            $"{key.Column}_{key.Row}.webp");

        return File.Exists(tilePath) ? tilePath : null;
    }

    public static MagickImage? LoadTile(TilePyramidInfo pyramid, TileKey key)
    {
        var path = GetTilePath(pyramid, key);
        if (path is null) return null;

        try
        {
            return MagickSafeReader.Read(path);
        }
        catch
        {
            return null;
        }
    }

    public static (int Columns, int Rows) GetLevelDimensions(TilePyramidInfo pyramid, int level)
    {
        var (levelWidth, levelHeight) = GetLevelPixelSize(pyramid, level);
        var cols = (int)Math.Ceiling((double)levelWidth / pyramid.TileSize);
        var rows = (int)Math.Ceiling((double)levelHeight / pyramid.TileSize);
        return (cols, rows);
    }

    public static (int Width, int Height) GetLevelPixelSize(TilePyramidInfo pyramid, int level)
    {
        var clampedLevel = Math.Clamp(level, 0, pyramid.MaxLevel);
        var scale = Math.Pow(2, clampedLevel - pyramid.MaxLevel);
        return (
            Math.Max(1, (int)Math.Ceiling(pyramid.SourceWidth * scale)),
            Math.Max(1, (int)Math.Ceiling(pyramid.SourceHeight * scale)));
    }

    public static int ChooseLevel(TilePyramidInfo pyramid, double viewportWidth, double viewportHeight, double zoomScale)
    {
        var minLevel = Math.Clamp(pyramid.MinLevel, 0, pyramid.MaxLevel);
        if (viewportWidth <= 0 || viewportHeight <= 0 || zoomScale <= 0)
            return Math.Max(minLevel, pyramid.MaxLevel - 4);

        var baselineFit = Math.Min(viewportWidth / Math.Max(1, pyramid.SourceWidth), viewportHeight / Math.Max(1, pyramid.SourceHeight));
        if (!double.IsFinite(baselineFit) || baselineFit <= 0)
            return Math.Max(minLevel, pyramid.MaxLevel - 4);

        var effectiveSourceScale = Math.Clamp(baselineFit * zoomScale, 0.0001, 1.0);
        var level = pyramid.MaxLevel + (int)Math.Ceiling(Math.Log2(effectiveSourceScale));
        return Math.Clamp(level, minLevel, pyramid.MaxLevel);
    }

    /// <summary>A tile's rectangle in its level's pixels, overlap included, as the canvas places it.</summary>
    public static Int32Rect GetTileBounds(TilePyramidInfo pyramid, TileKey key)
    {
        var (levelWidth, levelHeight) = GetLevelPixelSize(pyramid, key.Level);
        var (columns, rows) = GetLevelDimensions(pyramid, key.Level);
        var overlap = pyramid.Overlap;
        var x = Math.Max(0, key.Column * pyramid.TileSize - (key.Column > 0 ? overlap : 0));
        var y = Math.Max(0, key.Row * pyramid.TileSize - (key.Row > 0 ? overlap : 0));
        var width = pyramid.TileSize + (key.Column > 0 ? overlap : 0) + (key.Column < columns - 1 ? overlap : 0);
        var height = pyramid.TileSize + (key.Row > 0 ? overlap : 0) + (key.Row < rows - 1 ? overlap : 0);
        return new Int32Rect(x, y, Math.Max(0, Math.Min(width, levelWidth - x)), Math.Max(0, Math.Min(height, levelHeight - y)));
    }

    /// <summary>
    /// The full-resolution rectangle a tile shows and the size it is drawn at. Levels halve, so at a
    /// level that matches one the slide stores, the read needs no resampling.
    /// </summary>
    public static SlideRegion GetSourceRegion(TilePyramidInfo pyramid, TileKey key)
    {
        var bounds = GetTileBounds(pyramid, key);
        var shift = pyramid.MaxLevel - Math.Clamp(key.Level, 0, pyramid.MaxLevel);
        var x = (long)bounds.X << shift;
        var y = (long)bounds.Y << shift;
        var width = Math.Max(1, Math.Min((long)bounds.Width << shift, pyramid.SourceWidth - x));
        var height = Math.Max(1, Math.Min((long)bounds.Height << shift, pyramid.SourceHeight - y));
        return new SlideRegion(x, y, width, height, Math.Max(1, bounds.Width), Math.Max(1, bounds.Height));
    }

    /// <summary>
    /// A tile for the canvas. Cached pyramids read their WebP file; a missing one is skipped as
    /// before. Whole-slide tiles come from the decode host, and a failed read is reported so the
    /// canvas can draw an error tile.
    /// </summary>
    public static TileLoadResult LoadTileForDisplay(TilePyramidInfo pyramid, TileKey key)
        => pyramid.IsWholeSlide
            ? WholeSlideService.LoadTile(pyramid, key)
            : new TileLoadResult(LoadTileBitmap(pyramid, key));

    public static IReadOnlyList<TileKey> GetVisibleTiles(
        TilePyramidInfo pyramid,
        int level,
        double viewportWidth,
        double viewportHeight,
        double zoomScale,
        double translateX,
        double translateY,
        double rotation,
        bool flipHorizontal,
        bool flipVertical)
    {
        var clampedLevel = Math.Clamp(level, 0, pyramid.MaxLevel);
        var (columns, rows) = GetLevelDimensions(pyramid, clampedLevel);
        if (columns <= 0 || rows <= 0)
            return [];

        if (viewportWidth <= 0 || viewportHeight <= 0 || zoomScale <= 0 ||
            Math.Abs(rotation % 360) > 0.001 || flipHorizontal || flipVertical)
        {
            return EnumerateTiles(clampedLevel, 0, columns - 1, 0, rows - 1);
        }

        var (levelWidth, levelHeight) = GetLevelPixelSize(pyramid, clampedLevel);
        var fit = Math.Min(viewportWidth / levelWidth, viewportHeight / levelHeight);
        if (!double.IsFinite(fit) || fit <= 0)
            return EnumerateTiles(clampedLevel, 0, columns - 1, 0, rows - 1);

        var renderedWidth = levelWidth * fit;
        var renderedHeight = levelHeight * fit;
        var offsetX = (viewportWidth - renderedWidth) / 2.0;
        var offsetY = (viewportHeight - renderedHeight) / 2.0;
        var centerX = viewportWidth / 2.0;
        var centerY = viewportHeight / 2.0;

        var leftUntransformed = centerX + (0 - centerX - translateX) / zoomScale;
        var rightUntransformed = centerX + (viewportWidth - centerX - translateX) / zoomScale;
        var topUntransformed = centerY + (0 - centerY - translateY) / zoomScale;
        var bottomUntransformed = centerY + (viewportHeight - centerY - translateY) / zoomScale;

        var visibleLeft = Math.Min(leftUntransformed, rightUntransformed);
        var visibleRight = Math.Max(leftUntransformed, rightUntransformed);
        var visibleTop = Math.Min(topUntransformed, bottomUntransformed);
        var visibleBottom = Math.Max(topUntransformed, bottomUntransformed);

        var levelLeft = (visibleLeft - offsetX) / fit;
        var levelRight = (visibleRight - offsetX) / fit;
        var levelTop = (visibleTop - offsetY) / fit;
        var levelBottom = (visibleBottom - offsetY) / fit;

        var firstColumn = Math.Clamp((int)Math.Floor(levelLeft / pyramid.TileSize) - 1, 0, columns - 1);
        var lastColumn = Math.Clamp((int)Math.Floor(levelRight / pyramid.TileSize) + 1, 0, columns - 1);
        var firstRow = Math.Clamp((int)Math.Floor(levelTop / pyramid.TileSize) - 1, 0, rows - 1);
        var lastRow = Math.Clamp((int)Math.Floor(levelBottom / pyramid.TileSize) + 1, 0, rows - 1);

        return EnumerateTiles(clampedLevel, firstColumn, lastColumn, firstRow, lastRow);
    }

    public static BitmapSource? LoadTileBitmap(TilePyramidInfo pyramid, TileKey key)
    {
        using var image = LoadTile(pyramid, key);
        return image is null ? null : MagickToBitmap(image);
    }

    public static void ClearCache(string sourcePath, string? cacheRoot = null, int? pageIndex = null)
    {
        cacheRoot ??= GetDefaultCacheRoot();
        var cacheDirs = pageIndex is int page
            ? [Path.Combine(cacheRoot, ComputeSourceKey(sourcePath, page))]
            : Directory.Exists(cacheRoot)
                ? Directory.EnumerateDirectories(cacheRoot)
                    .Where(dir => TryReadPyramidInfo(Path.Combine(dir, "pyramid.json"))?.SourcePath == sourcePath)
                    .ToList()
                : [];

        foreach (var cacheDir in cacheDirs)
        {
            try
            {
                if (Directory.Exists(cacheDir))
                    Directory.Delete(cacheDir, recursive: true);
            }
            catch (Exception ex) { _log.LogDebug(ex, "tile-cache: could not remove {Dir}", cacheDir); }
        }
    }

    private static string GetDefaultCacheRoot()
    {
        return AppStorage.TryGetAppDirectory("tiles") ?? Path.Combine(Path.GetTempPath(), "Images", "tiles");
    }

    private static string ComputeSourceKey(string path, int pageIndex)
    {
        try
        {
            var fullPath = Path.GetFullPath(path).ToLowerInvariant();
            var info = new FileInfo(path);
            // Up to 0.2.32 a turned photo was cached the way it's stored, so older entries don't count.
            var input = $"{fullPath}|{info.Length}|{info.LastWriteTimeUtc.Ticks}|page:{Math.Max(0, pageIndex)}|upright";
            var hash = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(input));
            return Convert.ToHexStringLower(hash)[..16];
        }
        catch
        {
            return Guid.NewGuid().ToString("N")[..16];
        }
    }

    private static IReadOnlyList<TileKey> EnumerateTiles(int level, int firstColumn, int lastColumn, int firstRow, int lastRow)
    {
        var tiles = new List<TileKey>();
        for (var row = firstRow; row <= lastRow; row++)
        {
            for (var col = firstColumn; col <= lastColumn; col++)
                tiles.Add(new TileKey(level, col, row));
        }

        return tiles;
    }

    private static BitmapSource MagickToBitmap(IMagickImage<float> image)
    {
        image.Format = MagickFormat.Bgra;
        image.Alpha(AlphaAction.Set);

        var width = (int)image.Width;
        var height = (int)image.Height;
        var stride = checked(width * 4);
        var expectedLength = checked(stride * height);
        var pixels = image.GetPixelsUnsafe().ToByteArray(PixelMapping.BGRA)
                     ?? throw new InvalidOperationException("Magick.NET returned null tile buffer.");

        if (pixels.Length != expectedLength)
            throw new InvalidOperationException("Magick.NET returned an unexpected tile buffer size.");

        var bitmap = new WriteableBitmap(width, height, 96, 96, System.Windows.Media.PixelFormats.Bgra32, null);
        bitmap.Lock();
        try
        {
            Marshal.Copy(pixels, 0, bitmap.BackBuffer, pixels.Length);
            bitmap.AddDirtyRect(new Int32Rect(0, 0, width, height));
        }
        finally
        {
            bitmap.Unlock();
        }

        bitmap.Freeze();
        return bitmap;
    }

    private static void WritePyramidInfo(string path, TilePyramidInfo info)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(info);
        var directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
            Directory.CreateDirectory(directory);

        var tempPath = Path.Combine(
            string.IsNullOrEmpty(directory) ? "." : directory,
            $"{Path.GetFileName(path)}.{Guid.NewGuid():N}.tmp");

        try
        {
            File.WriteAllText(tempPath, json, System.Text.Encoding.UTF8);
            File.Move(tempPath, path, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch
            {
                // Stale temp manifests are harmless and stay in the disposable cache.
            }
        }
    }

    private static void TouchCacheDirectory(string cacheDir)
    {
        try
        {
            if (Directory.Exists(cacheDir))
                Directory.SetLastWriteTimeUtc(cacheDir, DateTime.UtcNow);
        }
        catch
        {
            // Best effort; cache freshness must never block image loading.
        }
    }

    private static void TryDeleteCacheDirectory(string cacheDir)
    {
        try
        {
            if (Directory.Exists(cacheDir))
            {
                Directory.Delete(cacheDir, recursive: true);
                UnprotectCacheDirectory(cacheDir);
            }
        }
        catch
        {
            // Partial tile caches are disposable and a later clear/eviction can retry.
        }
    }

    public static TileCacheHealth GetHealth()
    {
        var root = GetDefaultCacheRoot();
        if (!Directory.Exists(root))
            return new TileCacheHealth(false, root, 0, 0, DefaultCapBytes, null);

        try
        {
            var dirs = Directory.GetDirectories(root);
            long totalBytes = 0;
            DateTime? oldest = null;

            foreach (var dir in dirs)
            {
                var dirInfo = new DirectoryInfo(dir);
                foreach (var file in dirInfo.EnumerateFiles("*", SearchOption.AllDirectories))
                {
                    totalBytes += file.Length;
                    var lastWrite = file.LastWriteTimeUtc;
                    if (oldest is null || lastWrite < oldest)
                        oldest = lastWrite;
                }
            }

            return new TileCacheHealth(true, root, dirs.Length, totalBytes,
                DefaultCapBytes, oldest);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "tile-cache: could not compute health");
            return new TileCacheHealth(true, root, 0, 0, DefaultCapBytes, null);
        }
    }

    public static (int Deleted, long DeletedBytes) ClearAll()
    {
        var root = GetDefaultCacheRoot();
        if (!Directory.Exists(root))
            return (0, 0);

        var deleted = 0;
        long deletedBytes = 0;

        try
        {
            foreach (var dir in Directory.GetDirectories(root))
            {
                var dirInfo = new DirectoryInfo(dir);
                var size = dirInfo.EnumerateFiles("*", SearchOption.AllDirectories)
                    .Sum(f => f.Length);

                try
                {
                    Directory.Delete(dir, recursive: true);
                    deleted++;
                    deletedBytes += size;
                    UnprotectCacheDirectory(dir);
                }
                catch (Exception ex) { _log.LogDebug(ex, "tile-cache: could not clear {Dir}", dir); }
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "tile-cache: error during clear");
        }

        return (deleted, deletedBytes);
    }

    public static void EvictIfOverCap()
    {
        var root = GetDefaultCacheRoot();
        EvictIfOverCap(root, SnapshotProtectedCacheDirs(root));
    }

    internal static void EvictIfOverCap(string root, string? activeCacheDir, long capBytes = DefaultCapBytes)
    {
        EvictIfOverCap(
            root,
            string.IsNullOrWhiteSpace(activeCacheDir) ? [] : [Path.GetFullPath(activeCacheDir)],
            capBytes);
    }

    internal static void EvictIfOverCap(string root, IEnumerable<string> protectedCacheDirs, long capBytes = DefaultCapBytes)
    {
        if (!Directory.Exists(root)) return;

        try
        {
            var dirs = Directory.GetDirectories(root)
                .Select(d => new DirectoryInfo(d))
                .OrderBy(d => d.LastWriteTimeUtc)
                .ToList();

            long totalBytes = dirs.Sum(d =>
                d.EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length));

            var cutoffUtc = DateTime.UtcNow.AddDays(-MaxAgeDays);
            var protectedDirs = NormalizeProtectedCacheDirs(protectedCacheDirs);

            foreach (var dir in dirs)
            {
                if (totalBytes <= capBytes && dir.LastWriteTimeUtc >= cutoffUtc)
                    break;

                // Never evict pyramids currently backing a tile surface, even
                // when one protected pyramid alone exceeds the cap.
                if (protectedDirs.Contains(dir.FullName))
                    continue;

                var size = dir.EnumerateFiles("*", SearchOption.AllDirectories)
                    .Sum(f => f.Length);
                try
                {
                    dir.Delete(recursive: true);
                    totalBytes -= size;
                    UnprotectCacheDirectory(dir.FullName);
                    _log.LogDebug("tile-cache: evicted {Dir} ({Size} bytes)", dir.Name, size);
                }
                catch (Exception ex) { _log.LogDebug(ex, "tile-cache: could not evict {Dir}", dir.Name); }
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "tile-cache: eviction error");
        }
    }

    private static void ProtectCacheDirectory(string cacheDir)
        => ProtectedCacheDirs[Path.GetFullPath(cacheDir)] = 0;

    private static void UnprotectCacheDirectory(string cacheDir)
    {
        var fullPath = Path.GetFullPath(cacheDir);
        ProtectedCacheDirs.TryRemove(fullPath, out _);
        BuildingCacheDirs.TryRemove(fullPath, out _);
    }

    private static HashSet<string> SnapshotProtectedCacheDirs(string root)
    {
        var protectedDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cutoffUtc = DateTime.UtcNow.AddDays(-MaxAgeDays);
        var fullRoot = Path.GetFullPath(root);

        foreach (var cacheDir in ProtectedCacheDirs.Keys)
        {
            try
            {
                var fullPath = Path.GetFullPath(cacheDir);
                if (!fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase) ||
                    !Directory.Exists(fullPath) ||
                    Directory.GetLastWriteTimeUtc(fullPath) < cutoffUtc)
                {
                    ProtectedCacheDirs.TryRemove(cacheDir, out _);
                    continue;
                }

                protectedDirs.Add(fullPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
                ProtectedCacheDirs.TryRemove(cacheDir, out _);
            }
        }

        foreach (var cacheDir in BuildingCacheDirs.Keys)
        {
            try
            {
                protectedDirs.Add(Path.GetFullPath(cacheDir));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
                BuildingCacheDirs.TryRemove(cacheDir, out _);
            }
        }

        return protectedDirs;
    }

    private static HashSet<string> NormalizeProtectedCacheDirs(IEnumerable<string> protectedCacheDirs)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dir in protectedCacheDirs)
        {
            if (string.IsNullOrWhiteSpace(dir))
                continue;

            try
            {
                set.Add(Path.GetFullPath(dir));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
            }
        }

        return set;
    }

    private static TilePyramidInfo? TryReadPyramidInfo(string path)
    {
        try
        {
            var json = BoundedTextFileReader.ReadUtf8(
                path,
                BoundedTextFileReader.MaxServiceMetadataBytes,
                "Tile-pyramid metadata");
            return System.Text.Json.JsonSerializer.Deserialize<TilePyramidInfo>(json);
        }
        catch
        {
            return null;
        }
    }

    private static TilePyramidInfo? TryReadReusablePyramidInfo(string infoPath, string sourcePath)
    {
        if (!File.Exists(infoPath))
            return null;

        var existing = TryReadPyramidInfo(infoPath);
        if (existing is null || !string.Equals(existing.SourcePath, sourcePath, StringComparison.OrdinalIgnoreCase))
            return null;
        // A tone-mapped pyramid is kept only while the settings would map it the same way. One from
        // before the key was recorded is built again once; one that needed no mapping always serves.
        var extension = Path.GetExtension(sourcePath);
        if (ToneMapService.IsCandidateExtension(extension) &&
            existing.ToneMapKey != NotToneMapped &&
            existing.ToneMapKey != ToneMapKeyFor(extension))
            return null;

        TouchCacheDirectory(existing.CacheDirectory);
        return existing;
    }

    /// <summary>
    /// How the current settings map a picture of this type that needs tone mapping: through the
    /// OpenColorIO view, named with its display and cube size, or with the curve's operator.
    /// </summary>
    internal static string ToneMapKeyFor(string extension)
        => ToneMapService.KeyFor(extension, ImageLoader.HdrToneMap);
}
