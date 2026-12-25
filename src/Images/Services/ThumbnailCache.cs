using System.Collections.Concurrent;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageMagick;
using Microsoft.Extensions.Logging;

namespace Images.Services;

public sealed record ThumbnailCacheHealth(
    bool IsAvailable,
    string? Root,
    long Bytes,
    int FileCount,
    int TempFileCount,
    long CapBytes,
    DateTime? LastEvictionSweepUtc,
    string? Error = null);

public sealed record ThumbnailCacheClearResult(
    bool IsAvailable,
    string? Root,
    int DeletedCount,
    long DeletedBytes,
    int FailedCount);

/// <summary>The cache folder after <see cref="ThumbnailCache.SetAside"/> moved it out of the way.</summary>
public sealed record ThumbnailCacheSetAside(string SetAsidePath, int FileCount, long Bytes);

/// <summary>
/// V20-04: on-disk thumbnail cache at <c>%LOCALAPPDATA%\Images\thumbs\<AB>\<full-hash>.webp</c>.
/// Keyed by SHA1(path.lower() + mtime_ticks + size_bytes) so the key survives path renames
/// (different key ⇒ different thumb) and file edits (different mtime ⇒ different thumb).
///
/// Git-like 2-char partition directory avoids a single 100K-entry directory on large libraries.
///
/// Per SCH-01: the cache is disposable. Deleting the thumbs dir is always a safe recovery —
/// everything rebuilds from originals on next access.
///
/// The main viewer consumes this as a compact folder preview strip. Cached WebP files stay
/// disposable implementation detail; callers receive frozen WPF image sources.
/// </summary>
public sealed class ThumbnailCache
{
    public const int DefaultThumbSize = 256;
    public const long DefaultDiskCapBytes = 512L * 1024 * 1024; // 512 MB
    private const string SetAsideMarker = ".cleared-";

    private readonly string _root;
    private readonly int _thumbSize;
    private readonly long _capBytes;
    private readonly bool _isAvailable;
    private readonly Func<string, MagickImage> _readFirstFrame;
    // The whole picture, for a thumbnail drawn with saved edits whose crops and marks count its pixels.
    private readonly Func<string, MagickImage> _readFullFrame;
    private readonly Func<string, int, BitmapSource?> _decodeWithWindows;
    // An 8-bit HEIF or AVIF decodes faster through the Windows codec and skips the HDR probe's
    // second decode, so these go to Windows first, as the viewer does. Without the codec, or for a
    // deeper file, the bundled libheif still runs.
    private static readonly HashSet<string> WindowsFirstExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".heic", ".heif", ".hif", ".avif"
    };
    // Cache keys of files that didn't decode. A changed size or modified time gives a new key.
    private readonly ConcurrentDictionary<string, bool> _failedKeys = new(StringComparer.Ordinal);
    private readonly ILogger _log = Log.For<ThumbnailCache>();
    private readonly object _evictionSync = new();
    private DateTime _lastEvictionSweepUtc = DateTime.MinValue;

    public static readonly ThumbnailCache Instance = CreateDefault();

    private static ThumbnailCache CreateDefault()
        => CreateDefault(() => AppStorage.TryGetAppDirectory("thumbs"));

    internal static ThumbnailCache CreateDefault(Func<string?> getRoot)
    {
        ArgumentNullException.ThrowIfNull(getRoot);

        var root = getRoot();
        return root is null
            ? new ThumbnailCache(string.Empty, DefaultThumbSize, DefaultDiskCapBytes, isAvailable: false)
            : new ThumbnailCache(root, DefaultThumbSize, DefaultDiskCapBytes, isAvailable: true, hostPool: DecodeHostPool.Default);
    }

    public ThumbnailCache(string root, int thumbSize, long diskCapBytes)
        : this(root, thumbSize, diskCapBytes, isAvailable: true)
    {
    }

    internal ThumbnailCache(
        string root,
        Func<string, MagickImage> readFirstFrame,
        Func<string, int, BitmapSource?>? decodeWithWindows = null)
        : this(root, DefaultThumbSize, DefaultDiskCapBytes, isAvailable: true, readFirstFrame, decodeWithWindows)
    {
    }

    internal ThumbnailCache(string root, DecodeHostPool hostPool)
        : this(root, DefaultThumbSize, DefaultDiskCapBytes, isAvailable: true, hostPool: hostPool)
    {
    }

    private ThumbnailCache(
        string root,
        int thumbSize,
        long diskCapBytes,
        bool isAvailable,
        Func<string, MagickImage>? readFirstFrame = null,
        Func<string, int, BitmapSource?>? decodeWithWindows = null,
        DecodeHostPool? hostPool = null)
    {
        _root = root;
        _thumbSize = thumbSize;
        _capBytes = diskCapBytes;
        _isAvailable = isAvailable;
        // ImageMagick reads files it hasn't been asked to open, so it reads them in a child process
        // that can be stopped. Without Images.DecodeHost.exe beside the app it reads them here.
        _readFirstFrame = readFirstFrame ?? (hostPool is null
            ? path => ReadFirstFrameForThumbnail(path, thumbSize)
            : path => ReadFirstFrameInHost(hostPool, path, thumbSize));
        _readFullFrame = readFirstFrame ?? (hostPool is null
            ? path => ReadFirstFrameForThumbnail(path, MagickSecurityPolicy.RenderDimensionLimitPixels)
            : path => ReadFirstFrameInHost(hostPool, path, MagickSecurityPolicy.RenderDimensionLimitPixels));
        _decodeWithWindows = decodeWithWindows ?? ImageLoader.TryLoadWicPreview;
    }

    /// <summary>
    /// Return the path a thumbnail for <paramref name="sourcePath"/> would occupy. Creates the
    /// partition subdir. Does NOT create the file; use <see cref="TryGet"/> or
    /// <see cref="GenerateAndCache"/> for that.
    /// </summary>
    public string GetCachePath(string sourcePath, long mtimeTicks, long sizeBytes)
        => GetCachePath(sourcePath, mtimeTicks, sizeBytes, NonDestructiveEditService.DisplayToken(sourcePath));

    /// <summary>
    /// <paramref name="editToken"/> is "" for the thumbnail of the file as it is, and the token of
    /// its saved edits for the thumbnail that shows them.
    /// </summary>
    private string GetCachePath(string sourcePath, long mtimeTicks, long sizeBytes, string editToken)
    {
        if (!_isAvailable)
            throw new InvalidOperationException("Thumbnail cache storage is not available.");

        var key = ComputeKey(sourcePath, mtimeTicks, sizeBytes, editToken);
        var partition = key[..2];
        var dir = Path.Combine(_root, partition);
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, key + ".webp");
    }

    /// <summary>
    /// Fast-path: if a fresh thumb is already cached, return its bytes; else null.
    /// </summary>
    public byte[]? TryGet(string sourcePath)
    {
        if (!_isAvailable) return null;

        try
        {
            var fi = new FileInfo(sourcePath);
            if (!fi.Exists) return null;
            var cachePath = GetCachePath(sourcePath, fi.LastWriteTimeUtc.Ticks, fi.Length);
            if (!File.Exists(cachePath))
                cachePath = GetCachePath(sourcePath, fi.LastWriteTimeUtc.Ticks, fi.Length, editToken: "");
            return File.Exists(cachePath) ? File.ReadAllBytes(cachePath) : null;
        }
        catch (IOException ex)
        {
            _log.LogDebug(ex, "TryGet failed for {Path}", sourcePath);
            return null;
        }
    }

    /// <summary>
    /// Decode <paramref name="sourcePath"/> via Magick.NET, resize to the cache thumb size with
    /// aspect ratio preserved (longest edge = <see cref="_thumbSize"/>), re-encode as WebP, write
    /// to the cache path. Returns the cache path on success, null on any failure. Documents and
    /// archives are never decoded here; see <see cref="StoreRendered"/>. This is always the file as
    /// it is: a thumbnail that shows saved edits comes from <see cref="GenerateEditedAndCache"/> or
    /// <see cref="StoreRendered"/>.
    /// </summary>
    public string? GenerateAndCache(string sourcePath, CancellationToken ct = default)
    {
        if (!_isAvailable) return null;

        string? cachePath = null;
        try
        {
            ct.ThrowIfCancellationRequested();
            var fi = new FileInfo(sourcePath);
            if (!fi.Exists) return null;
            cachePath = GetCachePath(sourcePath, fi.LastWriteTimeUtc.Ticks, fi.Length, editToken: "");
            if (File.Exists(cachePath)) return cachePath;
            if (_failedKeys.ContainsKey(cachePath)) return null;
            if (CloudFileState.IsOnlineOnly(sourcePath)) return null;
            if (BackgroundDecodePolicy.GetHeldType(sourcePath) is not null) return null;

            CodecRuntime.Configure();
            ct.ThrowIfCancellationRequested();
            if (WindowsFirstExtensions.Contains(Path.GetExtension(sourcePath)) &&
                _decodeWithWindows(sourcePath, _thumbSize) is { } decoded)
            {
                using var fromWindows = ToThumbnailImage(decoded);
                return Store(fromWindows, cachePath, sourcePath, ct);
            }

            using var image = _readFirstFrame(sourcePath);
            ct.ThrowIfCancellationRequested();
            return Store(image, cachePath, sourcePath, ct);
        }
        catch (Exception ex)
        {
            // A locked file or a canceled load can work next time. A file that doesn't decode won't.
            if (cachePath is not null && ex is not (OperationCanceledException or IOException or UnauthorizedAccessException))
                _failedKeys[cachePath] = true;
            _log.LogDebug(ex, "GenerateAndCache failed for {Path}", sourcePath);
            return null;
        }
    }

    /// <summary>
    /// V140-141: the thumbnail of a picture with saved edits, drawn from the whole picture (read in
    /// the decode host when there is one) with its enabled edits, as the viewer shows it. Null when it
    /// has none, or when they aren't drawn here: an 8BF filter step runs a plug-in, so it only runs
    /// when someone opens the picture, and a camera raw's edits sit on its developed picture. Those
    /// tiles keep the file's own thumbnail until the picture is opened.
    /// </summary>
    internal string? GenerateEditedAndCache(string sourcePath, FileInfo file, CancellationToken ct = default)
    {
        if (!_isAvailable) return null;

        var token = NonDestructiveEditService.DisplayToken(sourcePath);
        if (token.Length == 0 ||
            SupportedImageFormats.RawExtensions.Contains(Path.GetExtension(sourcePath), StringComparer.OrdinalIgnoreCase))
            return null;

        string? cachePath = null;
        try
        {
            cachePath = GetCachePath(sourcePath, file.LastWriteTimeUtc.Ticks, file.Length, token);
            if (File.Exists(cachePath)) return cachePath;
            if (_failedKeys.ContainsKey(cachePath) || BackgroundDecodePolicy.GetHeldType(sourcePath) is not null) return null;

            var operations = NonDestructiveEditService.GetOperations(new NonDestructiveEditService().LoadSnapshot(sourcePath))
                .Where(operation => operation.Enabled)
                .ToList();
            if (operations.Count == 0 || operations.Any(operation =>
                    string.Equals(operation.Kind?.Trim(), FilterPluginService.OperationKind, StringComparison.OrdinalIgnoreCase) ||
                    RawDevelopService.IsDevelopKind(operation.Kind)))
                return null;

            CodecRuntime.Configure();
            ct.ThrowIfCancellationRequested();
            using var image = _readFullFrame(sourcePath);
            ct.ThrowIfCancellationRequested();
            NonDestructiveEditService.ApplyOperations(image, operations);
            return Store(image, cachePath, sourcePath, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (cachePath is not null && ex is not (IOException or UnauthorizedAccessException))
                _failedKeys[cachePath] = true;
            _log.LogDebug(ex, "GenerateEditedAndCache failed for {Path}", sourcePath);
            return null;
        }
    }

    /// <summary>
    /// Caches the picture someone just opened as the thumbnail of <paramref name="sourcePath"/>. A
    /// document gets one that way without being rendered a second time, and a picture with saved
    /// edits gets one that shows them, kept apart from the thumbnail of the file as it is. Returns
    /// null on any failure.
    /// </summary>
    public ImageSource? StoreRendered(string sourcePath, BitmapSource rendered)
    {
        ArgumentNullException.ThrowIfNull(rendered);
        if (!_isAvailable) return null;

        try
        {
            var fi = new FileInfo(sourcePath);
            if (!fi.Exists) return null;
            var cachePath = GetCachePath(sourcePath, fi.LastWriteTimeUtc.Ticks, fi.Length);
            if (!File.Exists(cachePath))
            {
                CodecRuntime.Configure();
                using var image = ToThumbnailImage(rendered);
                cachePath = Store(image, cachePath, sourcePath, CancellationToken.None);
            }

            return LoadCachedThumbnail(cachePath);
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "StoreRendered failed for {Path}", sourcePath);
            return null;
        }
    }

    private MagickImage ToThumbnailImage(BitmapSource rendered)
    {
        var scale = Math.Min(1d, (double)_thumbSize / Math.Max(rendered.PixelWidth, rendered.PixelHeight));
        var scaled = new TransformedBitmap(rendered, new ScaleTransform(scale, scale));
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(scaled));
        using var png = new MemoryStream();
        encoder.Save(png);
        return MagickSafeReader.Read(png.ToArray(), ".png");
    }

    private string Store(MagickImage image, string cachePath, string sourcePath, CancellationToken ct)
    {
        image.Resize(new MagickGeometry((uint)_thumbSize, (uint)_thumbSize) { Greater = true });
        image.Strip(); // drop EXIF + XMP — thumbs don't need it, reduces bytes
        image.Quality = 80;
        image.Format = MagickFormat.WebP;
        // Lossy WebP smears soft edges and leaves colour under transparent pixels, so pictures
        // with transparency are stored exactly. Opaque photos keep the smaller lossy file.
        if (image.HasAlpha && !image.IsOpaque)
            image.Settings.SetDefine(MagickFormat.WebP, "lossless", true);
        ct.ThrowIfCancellationRequested();
        cachePath = WriteAtomically(image, cachePath);

        ImageEventSource.Instance.RecordThumbnailWrite();
        _log.LogDebug("thumb cached: {Cache} ({Bytes} bytes) from {Src}", cachePath, new FileInfo(cachePath).Length, sourcePath);
        ScheduleEvictionSweep();
        return cachePath;
    }

    private static string WriteAtomically(MagickImage image, string cachePath)
    {
        var dir = Path.GetDirectoryName(cachePath) ?? throw new IOException("Thumbnail cache path has no directory.");
        Directory.CreateDirectory(dir);

        var nameWithoutExtension = Path.GetFileNameWithoutExtension(cachePath);
        var tempPath = Path.Combine(dir, $"{nameWithoutExtension}.tmp-{Guid.NewGuid():N}.webp");

        try
        {
            using (var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.ReadWrite))
                image.Write(stream);

            try
            {
                File.Move(tempPath, cachePath);
                return cachePath;
            }
            catch (IOException) when (File.Exists(cachePath))
            {
                // Another navigation task or app instance completed the same thumbnail first.
                // Keep the complete winner and discard our duplicate temp file.
                return cachePath;
            }
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    private static MagickImage ReadFirstFrameForThumbnail(string sourcePath, int thumbSize)
    {
        // A RAW file's own preview is enough for a tile and skips decoding tens of megapixels.
        if (RawEmbeddedPreview.TryRead(sourcePath, thumbSize) is { } preview)
            return preview;

        using var frames = MagickSafeReader.ReadCollection(sourcePath, ThumbnailReadSettings(sourcePath, 0, thumbSize));
        if (frames.Count == 0)
            throw new InvalidOperationException("No thumbnail frame was decoded.");

        var image = (MagickImage)frames[0].Clone();
        try
        {
            ToneMapSceneLinear(image, sourcePath, thumbSize, ImageLoader.HdrToneMap);
            ImageLoader.ConvertCameraAdobeRgbToSrgb(image);
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Maps the thumbnail of an EXR, Radiance HDR or PFM picture the way the viewer maps the picture
    /// itself, here and in the decode host. The curve is measured on the whole picture and applied to
    /// the small one, which is averaged down so no resampling filter rings around a bright light.
    /// </summary>
    internal static void ToneMapSceneLinear(MagickImage image, string sourcePath, int maxEdge, ToneMapChoice toneMap)
    {
        var extension = Path.GetExtension(sourcePath);
        var pngColor = PngColorChunks.ForFile(sourcePath);
        if (!ToneMapService.IsSceneLinearExtension(extension) && pngColor is not { IsHdr: true })
            return;

        var size = new MagickGeometry((uint)Math.Max(1, maxEdge), (uint)Math.Max(1, maxEdge)) { Greater = true };
        ToneMapService.ApplyIfNeeded(image, extension, toneMap, small => small.Scale(size), pngColor);
    }

    /// <summary>
    /// How a thumbnail reads its frame, here and in the decode host. A JPEG is decoded at a reduced
    /// scale (libjpeg's DCT scaling) no smaller than twice <paramref name="maxEdge"/>, which the final
    /// resize then shrinks; other coders ignore the hint. It cut thumbnail CPU time by more than half
    /// in the benchmark in docs/perf.md. A JPEG smaller than the hint on either side gets no hint:
    /// ImageMagick's scale then works out to zero, and libjpeg decodes it at twice its size instead.
    /// </summary>
    internal static MagickReadSettings ThumbnailReadSettings(string path, int frame, int maxEdge)
    {
        var settings = new MagickReadSettings
        {
            FrameIndex = (uint)frame,
            FrameCount = 1,
            BackgroundColor = MagickColors.White
        };
        var hint = 2L * Math.Max(1, maxEdge);
        if (IsJpegAtLeast(path, hint))
            settings.SetDefine(MagickFormat.Jpeg, "size", $"{hint}x{hint}");
        return settings;
    }

    private static bool IsJpegAtLeast(string path, long edge)
    {
        try
        {
            Span<byte> head = stackalloc byte[3];
            using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) < head.Length ||
                    head[0] != 0xFF || head[1] != 0xD8 || head[2] != 0xFF)
                    return false;
            }

            using var header = MagickSafeReader.Ping(path);
            return header.Width >= edge && header.Height >= edge;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MagickException)
        {
            // The read that follows reports the problem; it just goes without the hint.
            return false;
        }
    }

    /// <summary>
    /// Reads the first frame in the decode host, already shrunk to the thumbnail size. A child that
    /// crashes or runs out of time or memory throws, and the tile shows that it failed.
    /// </summary>
    internal static MagickImage ReadFirstFrameInHost(DecodeHostPool hostPool, string sourcePath, int thumbSize)
    {
        // A whole-slide image comes from its smallest stored level, not the picture decoder.
        DecodedPixels decoded;
        try
        {
            decoded = WholeSlideService.TryReadThumbnail(hostPool, sourcePath, thumbSize) ?? hostPool.Decode(sourcePath, thumbSize, toneMap: ImageLoader.HdrToneMap);
        }
        catch (DecodeHostException) when (WholeSlideService.TryReadTiledTiffThumbnail(hostPool, sourcePath, thumbSize) is { } tiled)
        {
            decoded = tiled;
        }

        var image = new MagickImage();
        try
        {
            image.ReadPixels(decoded.Bgra, new PixelReadSettings((uint)decoded.Width, (uint)decoded.Height, StorageType.Char, PixelMapping.BGRA));
            // An opaque picture keeps the smaller lossy thumbnail, as it would have read here.
            if (image.IsOpaque)
                image.Alpha(AlphaAction.Off);
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Decodes a cached thumbnail into plain BGRA. The Windows WebP decoder can return a pixel
    /// format WPF doesn't know, which drew transparent thumbnails on black with streaks.
    /// </summary>
    internal static BitmapSource LoadCachedThumbnail(string cachePath)
    {
        using var image = MagickSafeReader.Read(cachePath);
        var width = (int)image.Width;
        var height = (int)image.Height;
        // Straight from the pixel buffer: the raw BGRA coder is outside the security policy.
        using var pixelCollection = image.GetPixels();
        var pixels = pixelCollection.ToByteArray(PixelMapping.BGRA)
            ?? throw new InvalidDataException("The cached thumbnail has no pixels.");
        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
        bitmap.Freeze();
        return bitmap;
    }

    private void ScheduleEvictionSweep()
    {
        lock (_evictionSync)
        {
            if ((DateTime.UtcNow - _lastEvictionSweepUtc) < TimeSpan.FromMinutes(5))
                return;

            _lastEvictionSweepUtc = DateTime.UtcNow;
        }

        _ = BackgroundTaskTracker.Queue("thumbnail-cache-eviction", EvictIfOverCap);
    }

    /// <summary>
    /// The thumbnail Windows already holds for an online-only file, or null. Tests pass their own.
    /// </summary>
    internal Func<string, int, BitmapSource?> CloudThumbnail { get; set; } = ShellThumbnail.TryGetCached;

    /// <summary>
    /// Gets a frozen WPF thumbnail image, generating the cache entry first when needed. A file
    /// that is still in the cloud is never downloaded for it: its tile gets the thumbnail Windows
    /// already holds, or none.
    /// </summary>
    public ImageSource? GetOrCreateImageSource(string sourcePath, CancellationToken ct = default)
    {
        if (!_isAvailable) return null;

        try
        {
            ct.ThrowIfCancellationRequested();
            var fi = new FileInfo(sourcePath);
            if (!fi.Exists) return null;

            var cachePath = GetCachePath(sourcePath, fi.LastWriteTimeUtc.Ticks, fi.Length);
            if (!File.Exists(cachePath))
            {
                if (CloudFileState.IsOnlineOnly(sourcePath))
                    return CloudThumbnail(sourcePath, _thumbSize) is { } fromWindows ? StoreRendered(sourcePath, fromWindows) : null;

                // An edited picture's tile shows its edits, as the viewer does, when they can be
                // drawn here. Otherwise it shows the file as it is until the picture is opened.
                cachePath = GenerateEditedAndCache(sourcePath, fi, ct) ?? GenerateAndCache(sourcePath, ct);
            }

            ct.ThrowIfCancellationRequested();
            if (cachePath is null || !File.Exists(cachePath)) return null;

            return LoadCachedThumbnail(cachePath);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            _log.LogDebug(ex, "GetOrCreateImageSource failed for {Path}", sourcePath);
            return null;
        }
    }

    public ThumbnailCacheHealth GetHealth()
    {
        if (!_isAvailable)
            return new ThumbnailCacheHealth(false, null, 0, 0, 0, _capBytes, null);

        try
        {
            if (!Directory.Exists(_root))
            {
                return new ThumbnailCacheHealth(
                    true,
                    _root,
                    0,
                    0,
                    0,
                    _capBytes,
                    LastEvictionSweepForHealth());
            }

            long bytes = 0;
            var files = 0;
            var tempFiles = 0;

            foreach (var path in Directory.EnumerateFiles(_root, "*.webp", SearchOption.AllDirectories))
            {
                var name = Path.GetFileName(path);
                var isTemp = name.Contains(".tmp-", StringComparison.OrdinalIgnoreCase);

                try
                {
                    var info = new FileInfo(path);
                    if (!info.Exists) continue;

                    if (isTemp)
                    {
                        tempFiles++;
                    }
                    else
                    {
                        files++;
                        bytes += info.Length;
                    }
                }
                catch
                {
                    // A thumbnail may be deleted while diagnostics scans the disposable cache.
                }
            }

            return new ThumbnailCacheHealth(
                true,
                _root,
                bytes,
                files,
                tempFiles,
                _capBytes,
                LastEvictionSweepForHealth());
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Thumbnail cache health scan failed");
            return new ThumbnailCacheHealth(
                false,
                _root,
                0,
                0,
                0,
                _capBytes,
                LastEvictionSweepForHealth(),
                ex.Message);
        }
    }

    public ThumbnailCacheClearResult Clear()
    {
        if (!_isAvailable)
            return new ThumbnailCacheClearResult(false, null, 0, 0, 0);

        _failedKeys.Clear();
        if (!Directory.Exists(_root))
            return new ThumbnailCacheClearResult(true, _root, 0, 0, 0);

        var deleted = 0;
        long deletedBytes = 0;
        var failed = 0;
        List<string> files;

        try
        {
            files = Directory.EnumerateFiles(_root, "*.webp", SearchOption.AllDirectories).ToList();
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not enumerate thumbnail cache for clearing");
            return new ThumbnailCacheClearResult(true, _root, 0, 0, 1);
        }

        foreach (var path in files)
        {
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists) continue;

                var length = info.Length;
                info.Delete();
                deleted++;
                deletedBytes += length;
            }
            catch (Exception ex)
            {
                failed++;
                _log.LogDebug(ex, "Could not delete thumbnail cache file {Path}", path);
            }
        }

        DeleteEmptyCacheDirectories();
        return new ThumbnailCacheClearResult(true, _root, deleted, deletedBytes, failed);
    }

    /// <summary>
    /// Empties the cache at once by renaming its folder, so the clear can still be undone. Returns
    /// null when there is no folder or it can't be moved, for example while a thumbnail in it is
    /// being written.
    /// </summary>
    public ThumbnailCacheSetAside? SetAside()
    {
        if (!_isAvailable || !Directory.Exists(_root))
            return null;

        var health = GetHealth();
        var setAsidePath = Path.TrimEndingDirectorySeparator(_root) + SetAsideMarker +
            DateTime.UtcNow.ToString("yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture) + "-" +
            Guid.NewGuid().ToString("N")[..8];
        try
        {
            Directory.Move(_root, setAsidePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogDebug(ex, "Could not move the thumbnail cache aside");
            return null;
        }

        _failedKeys.Clear();
        return new ThumbnailCacheSetAside(setAsidePath, health.FileCount, health.Bytes);
    }

    /// <summary>Puts a cache moved by <see cref="SetAside"/> back. Thumbnails made since then are kept.</summary>
    public bool RestoreSetAside(ThumbnailCacheSetAside setAside)
    {
        ArgumentNullException.ThrowIfNull(setAside);
        if (!_isAvailable || !Directory.Exists(setAside.SetAsidePath))
            return false;

        try
        {
            if (!Directory.Exists(_root))
            {
                Directory.Move(setAside.SetAsidePath, _root);
                return true;
            }

            foreach (var file in Directory.EnumerateFiles(setAside.SetAsidePath, "*", SearchOption.AllDirectories).ToList())
            {
                var target = Path.Combine(_root, Path.GetRelativePath(setAside.SetAsidePath, file));
                if (File.Exists(target))
                    continue;

                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                File.Move(file, target);
            }

            Directory.Delete(setAside.SetAsidePath, recursive: true);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning(ex, "Could not put the thumbnail cache back");
            return false;
        }
    }

    /// <summary>Deletes a cache moved by <see cref="SetAside"/> for good. Call from a background thread.</summary>
    public ThumbnailCacheClearResult DeleteSetAside(ThumbnailCacheSetAside setAside)
    {
        ArgumentNullException.ThrowIfNull(setAside);
        if (!Directory.Exists(setAside.SetAsidePath))
            return new ThumbnailCacheClearResult(_isAvailable, _root, 0, 0, 0);

        try
        {
            Directory.Delete(setAside.SetAsidePath, recursive: true);
            return new ThumbnailCacheClearResult(true, _root, setAside.FileCount, setAside.Bytes, 0);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning(ex, "Could not delete the cleared thumbnail cache {Path}", setAside.SetAsidePath);
            return new ThumbnailCacheClearResult(true, _root, 0, 0, 1);
        }
    }

    /// <summary>
    /// If the cache is over capacity, remove LRU entries until it's back under. Pure disk
    /// bookkeeping — call from a background thread.
    /// </summary>
    public void EvictIfOverCap()
    {
        if (!_isAvailable) return;

        try
        {
            DeleteStaleSetAsideFolders();
            if (!Directory.Exists(_root)) return;
            DeleteStaleTempFiles();

            var files = SnapshotEvictableFiles(Directory.EnumerateFiles(_root, "*.webp", SearchOption.AllDirectories))
                .OrderBy(file => file.LastAccessTimeUtc)
                .ToList();
            long total = 0;
            foreach (var f in files) total += f.Length;
            if (total <= _capBytes) return;

            _log.LogInformation("thumb cache over cap ({Total} MB / {Cap} MB) — evicting LRU",
                total / (1024 * 1024), _capBytes / (1024 * 1024));
            foreach (var f in files)
            {
                if (total <= _capBytes) break;
                try
                {
                    File.Delete(f.Path);
                    total -= f.Length;
                }
                catch
                {
                    // Eviction is best-effort; one locked/deleted file must not abort the sweep.
                }
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "EvictIfOverCap failed");
        }
    }

    internal static IReadOnlyList<ThumbnailCacheFileSnapshot> SnapshotEvictableFiles(IEnumerable<string> paths)
    {
        var files = new List<ThumbnailCacheFileSnapshot>();
        foreach (var path in paths)
        {
            if (Path.GetFileName(path).Contains(".tmp-", StringComparison.OrdinalIgnoreCase))
                continue;

            try
            {
                var info = new FileInfo(path);
                if (!info.Exists)
                    continue;

                files.Add(new ThumbnailCacheFileSnapshot(path, info.Length, info.LastAccessTimeUtc));
            }
            catch
            {
                // The file can vanish or become inaccessible between enumeration and stat.
            }
        }

        return files;
    }

    private void DeleteStaleTempFiles()
    {
        try
        {
            var cutoff = DateTime.UtcNow - TimeSpan.FromHours(1);
            foreach (var path in Directory.EnumerateFiles(_root, "*.tmp-*.webp", SearchOption.AllDirectories))
            {
                try
                {
                    var fi = new FileInfo(path);
                    if (fi.LastWriteTimeUtc < cutoff)
                        fi.Delete();
                }
                catch
                {
                    // Best-effort cleanup; temp files are disposable cache artifacts.
                }
            }
        }
        catch
        {
            // Best-effort cleanup; eviction itself can still continue.
        }
    }

    /// <summary>A cleared cache whose Undo window ended while Images was closing.</summary>
    private void DeleteStaleSetAsideFolders()
    {
        try
        {
            var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(_root));
            if (parent is null || !Directory.Exists(parent))
                return;

            // The folder keeps the cache's own times when it moves, so its name says when it was cleared.
            var prefix = Path.GetFileName(Path.TrimEndingDirectorySeparator(_root)) + SetAsideMarker;
            var cutoff = DateTime.UtcNow - TimeSpan.FromHours(1);
            foreach (var folder in Directory.EnumerateDirectories(parent, prefix + "*"))
            {
                try
                {
                    var stamp = Path.GetFileName(folder)[prefix.Length..].Split('-')[0];
                    if (DateTime.TryParseExact(stamp, "yyyyMMddHHmmss", System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var cleared) &&
                        cleared < cutoff)
                        Directory.Delete(folder, recursive: true);
                }
                catch
                {
                    // Best-effort cleanup; a later sweep tries again.
                }
            }
        }
        catch
        {
            // Best-effort cleanup; eviction itself can still continue.
        }
    }

    private void DeleteEmptyCacheDirectories()
    {
        try
        {
            if (!Directory.Exists(_root)) return;

            foreach (var directory in Directory.EnumerateDirectories(_root, "*", SearchOption.AllDirectories)
                         .OrderByDescending(path => path.Length))
            {
                try
                {
                    if (!Directory.EnumerateFileSystemEntries(directory).Any())
                        Directory.Delete(directory);
                }
                catch
                {
                    // Best-effort cleanup; empty partition folders are harmless.
                }
            }
        }
        catch
        {
            // Best-effort cleanup; the cache files were already handled above.
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Disposable temp file; a later eviction sweep removes stale leftovers.
        }
    }

    private static string ComputeKey(string sourcePath, long mtimeTicks, long sizeBytes, string editToken)
    {
        // Up to 0.2.32 a turned photo was cached the way it's stored, and up to 0.2.33 transparency
        // was stored lossy, so older entries don't count. A picture without edits keeps the key it had.
        // An EXR, Radiance HDR or PFM thumbnail is tone mapped, so it belongs to the mapping that made it.
        var extension = Path.GetExtension(sourcePath);
        var raw = sourcePath.ToLowerInvariant() + "|" + mtimeTicks + "|" + sizeBytes + "|upright|exact-alpha"
            + (editToken.Length == 0 ? "" : "|edits:" + editToken)
            + (ToneMapService.IsSceneLinearExtension(extension) ? "|tonemap:" + ToneMapService.KeyFor(extension, ImageLoader.HdrToneMap) : "");
        var bytes = Encoding.UTF8.GetBytes(raw);
        var hash = SHA1.HashData(bytes);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private DateTime? LastEvictionSweepForHealth()
        => _lastEvictionSweepUtc == DateTime.MinValue ? null : _lastEvictionSweepUtc;
}

internal sealed record ThumbnailCacheFileSnapshot(
    string Path,
    long Length,
    DateTime LastAccessTimeUtc);
