using System.IO;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <summary>
/// The OpenSlide Lab Pack on the viewer's side. Off by default. When it is on and the bundle is
/// staged beside the decode host, whole-slide files (Aperio, Hamamatsu, Leica, MIRAX, Sakura,
/// Ventana) and large tiled TIFFs open as a tile pyramid whose tiles the decode host reads region
/// by region, so the slide is never decoded whole and a crashing reader can't take the viewer down.
/// </summary>
public static class WholeSlideService
{
    /// <summary>Extensions only OpenSlide reads. Large .tif and .tiff files are tried too.</summary>
    public static readonly string[] SlideExtensions =
    [
        ".svs", ".ndpi", ".vms", ".vmu", ".scn", ".mrxs", ".svslide", ".bif"
    ];

    private static readonly HashSet<string> SlideExtensionSet = new(SlideExtensions, StringComparer.OrdinalIgnoreCase);
    private static readonly HashSet<string> TiledTiffExtensionSet = new([".tif", ".tiff"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// OpenSlide reads Sakura slides through SQLite, and SQLite 3.54.0 fixed flaws a crafted database
    /// file reaches (https://sqlite.org/cves.html). openslide-bin 4.0.1.2 bundles 3.53.2, so a
    /// .svslide waits for a pack whose versions.json names this or later.
    /// </summary>
    internal static readonly Version SakuraMinimumSqlite = new(3, 54, 0);
    private static readonly ILogger LogSink = Log.Get("Images.WholeSlide");
    private static volatile bool _enabled;
    private static DecodeHostPool? _poolOverride;
    private static DecodeHostPool? _tilePoolOverride;
    private static readonly Lazy<DecodeHostPool?> DefaultTilePool = new(() =>
        DecodeHostPool.Default is { } shared ? new DecodeHostPool(shared.HostPath, SlideTileHosts) : null);
    private static int _openAttempts;

    /// <summary>The "Open whole-slide images (Lab Pack)" setting. Turning it on lists slide files in folders.</summary>
    public static bool Enabled
    {
        get => _enabled;
        set
        {
            _enabled = value;
            DirectoryNavigator.IncludeExtensions(SlideExtensions, value);
        }
    }

    /// <summary>How many files were offered to the slide reader. For tests.</summary>
    internal static int OpenAttempts => Volatile.Read(ref _openAttempts);

    /// <summary>The decode host pool slides are read through. Tests point it at a built host.</summary>
    internal static DecodeHostPool? Pool
    {
        get => _poolOverride ?? DecodeHostPool.Default;
        set => _poolOverride = value;
    }

    /// <summary>
    /// How many decode hosts read a slide's tiles at once: half the logical processors, from 2 to 4.
    /// They are a pool of their own, so thumbnails keep the shared pool's two hosts.
    /// </summary>
    internal static readonly int SlideTileHosts = Math.Clamp(Environment.ProcessorCount / 2, 2, 4);

    /// <summary>The hosts tiles are read through. A test that sets only <see cref="Pool"/> reads tiles there too.</summary>
    internal static DecodeHostPool? TilePool
    {
        get => _tilePoolOverride ?? _poolOverride ?? DefaultTilePool.Value;
        set => _tilePoolOverride = value;
    }

    public static bool IsSlideExtension(string extension) => SlideExtensionSet.Contains(extension);

    /// <summary>
    /// True for a .dcm or .dicom file whose header says it is a whole-slide image, while the setting
    /// is on. Any one file of the series opens the whole slide; other DICOM stays with the picture decoder.
    /// </summary>
    internal static bool IsDicomSlide(string path) => Enabled && DicomSlide.IsWholeSlide(path);

    /// <summary>Whether the bundle sits beside the decode host the pool starts.</summary>
    public static bool IsStaged(DecodeHostPool? pool = null)
        => (pool ?? Pool) is { } host && File.Exists(OpenSlideLibrary.BundledPath(host.HostDirectory));

    /// <summary>
    /// The slide as a tile pyramid and the decoder line for it, or null when the Lab Pack is off,
    /// not staged, or OpenSlide doesn't recognize the file. A file only OpenSlide reads fails with
    /// the reason instead.
    /// </summary>
    internal static (TilePyramidInfo Pyramid, string DecoderUsed)? TryOpen(string path)
    {
        var extension = Path.GetExtension(path);
        var slideOnly = IsSlideExtension(extension);
        if (!Enabled || (!slideOnly && !TiledTiffExtensionSet.Contains(extension) && !DicomSlide.IsWholeSlide(path)))
            return null;

        Interlocked.Increment(ref _openAttempts);
        if (Pool is not { } pool || !IsStaged(pool))
        {
            return slideOnly
                ? throw new InvalidOperationException(
                    Strings.Format(nameof(Strings.WholeSlidePackRequiredFormat), Path.GetFileName(path)))
                : null;
        }

        if (string.Equals(extension, ".svslide", StringComparison.OrdinalIgnoreCase) &&
            !(BundledSqliteVersion(pool.HostDirectory) >= SakuraMinimumSqlite))
        {
            throw new InvalidOperationException(Localization.Strings.Format(
                nameof(Localization.Strings.WholeSlideSakuraHeldFormat),
                Path.GetFileName(path),
                SakuraMinimumSqlite.ToString(3)));
        }

        SlideDescription description;
        try
        {
            description = JsonSerializer.Deserialize<SlideDescription>(pool.ReadSlideInfo(path))
                ?? throw new InvalidDataException(Strings.WholeSlideEmptyDescription);
        }
        catch (Exception ex) when (!slideOnly && ex is DecodeHostException or IOException or JsonException)
        {
            LogSink.LogDebug(ex, "whole-slide: {Path} is not a slide, so it opens as a picture", path);
            return null;
        }
        catch (DecodeHostException ex)
        {
            throw new InvalidDataException(
                Localization.Strings.Format(nameof(Localization.Strings.WholeSlideUnreadableFormat), Path.GetFileName(path), ex.Reason), ex);
        }

        return (ToPyramid(path, description),
            Strings.FormatPlural("WholeSlideDecoderFormat",
                description.Levels.Count,
                description.Vendor,
                description.Levels.Count,
                ColorStatus(description)));
    }

    /// <summary>
    /// The SQLite version the staged pack's versions.json lists, or null when there's no list or no
    /// SQLite entry in it. "3.53.2-1" reads as 3.53.2.
    /// </summary>
    internal static Version? BundledSqliteVersion(string hostDirectory)
    {
        var folder = Path.GetDirectoryName(OpenSlideLibrary.BundledPath(hostDirectory));
        if (folder is null)
            return null;

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, "versions.json")));
            foreach (var entry in document.RootElement.GetProperty("versions").EnumerateArray())
            {
                if (entry.TryGetProperty("id", out var id) && id.GetString() == "sqlite3" &&
                    entry.TryGetProperty("version", out var version) && version.GetString() is { } text &&
                    Version.TryParse(text.Split('-')[0], out var parsed))
                    return parsed;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException)
        {
            LogSink.LogDebug(ex, "whole-slide: no readable versions.json beside the OpenSlide pack");
        }

        return null;
    }

    /// <summary>
    /// The ICC profile tiles are converted to in the decode host: none with colour management off,
    /// the monitor's profile on a legacy SDR monitor that has one, and sRGB otherwise.
    /// </summary>
    internal static byte[]? DisplayTargetProfile()
    {
        if (!ImageLoader.ColorManagedDisplay)
            return null;

        var display = DisplayColorService.Current;
        return display.UseLegacyMonitorProfile && display.ProfileData is { Length: > 0 and <= DecodeHostProtocol.MaxProfileBytes } monitor
            ? monitor
            : SlideHostReader.SrgbProfileBytes;
    }

    // The same words ImageLoader uses for a colour-managed picture.
    private static string ColorStatus(SlideDescription description)
    {
        if (!ImageLoader.ColorManagedDisplay)
            return "";

        var display = DisplayColorService.Current;
        if (description.IccProfileName is not null)
            return Strings.Format(nameof(Strings.WholeSlideColorManagedFormat), display.DestinationLabel);
        return display.UseLegacyMonitorProfile
            ? Strings.Format(nameof(Strings.WholeSlideUntaggedDisplayFormat), display.DestinationLabel)
            : Strings.WholeSlideUntaggedSrgb;
    }

    /// <summary>
    /// The slide's label, macro and thumbnail images, then any others it carries, read in the decode
    /// host and shrunk to fit <paramref name="maxEdge"/>. One that can't be read is left out.
    /// </summary>
    internal static IReadOnlyList<SlideImage> ReadAssociatedImages(TilePyramidInfo pyramid, int maxEdge = 640)
    {
        if (Pool is not { } pool || pyramid.SlideImages is not { Count: > 0 } names)
            return [];

        var target = DisplayTargetProfile();
        var images = new List<SlideImage>();
        foreach (var name in names.OrderBy(AssociatedRank).ThenBy(item => item, StringComparer.Ordinal))
        {
            try
            {
                var pixels = pool.ReadSlideAssociatedImage(pyramid.SourcePath, name, maxEdge, target);
                var bitmap = BitmapSource.Create(pixels.Width, pixels.Height, 96, 96, PixelFormats.Bgra32, null, pixels.Bgra, pixels.Width * 4);
                bitmap.Freeze();
                images.Add(new SlideImage(name, AssociatedCaption(name), bitmap));
            }
            catch (Exception ex) when (ex is DecodeHostException or IOException or UnauthorizedAccessException or ObjectDisposedException)
            {
                LogSink.LogWarning(ex, "whole-slide: the {Name} image of {Path} failed", name, pyramid.SourcePath);
            }
        }

        return images;
    }

    private static int AssociatedRank(string name) => name switch
    {
        "label" => 0,
        "macro" => 1,
        "thumbnail" => 2,
        _ => 3,
    };

    private static string AssociatedCaption(string name) => name switch
    {
        "label" => Localization.Strings.WholeSlideLabelImage,
        "macro" => Localization.Strings.WholeSlideMacroImage,
        "thumbnail" => Localization.Strings.WholeSlideThumbnailImage,
        _ => name,
    };

    /// <summary>
    /// The whole slide at no more than <paramref name="maxEdge"/> pixels, read in the decode host from
    /// the smallest stored level that covers it, or null when the file isn't a slide-only format or
    /// the Lab Pack is off or not staged. A slide never goes to the picture decoder for a thumbnail:
    /// ImageMagick refuses an edge past 32,768 pixels.
    /// </summary>
    internal static DecodedPixels? TryReadThumbnail(DecodeHostPool pool, string path, int maxEdge)
    {
        if (!Enabled)
            return null;

        var slideOnly = IsSlideExtension(Path.GetExtension(path));
        if ((!slideOnly && !DicomSlide.IsWholeSlide(path)) || !IsStaged(pool))
            return null;

        // A DICOM slide OpenSlide turns away still gets the picture decoder's try.
        return slideOnly ? ReadThumbnail(pool, path, maxEdge) : TryReadOptionalThumbnail(pool, path, maxEdge);
    }

    /// <summary>
    /// A thumbnail for a .tif or .tiff that the picture decoder couldn't read, if OpenSlide reads it
    /// as a tiled slide; otherwise null, and the decoder's error stands.
    /// </summary>
    internal static DecodedPixels? TryReadTiledTiffThumbnail(DecodeHostPool pool, string path, int maxEdge)
    {
        if (!Enabled || !TiledTiffExtensionSet.Contains(Path.GetExtension(path)) || !IsStaged(pool))
            return null;

        return TryReadOptionalThumbnail(pool, path, maxEdge);
    }

    private static DecodedPixels? TryReadOptionalThumbnail(DecodeHostPool pool, string path, int maxEdge)
    {
        try
        {
            return ReadThumbnail(pool, path, maxEdge);
        }
        catch (Exception ex) when (ex is DecodeHostException or IOException or JsonException or InvalidDataException)
        {
            LogSink.LogDebug(ex, "whole-slide: no slide thumbnail for {Path}", path);
            return null;
        }
    }

    private static DecodedPixels ReadThumbnail(DecodeHostPool pool, string path, int maxEdge)
    {
        var description = JsonSerializer.Deserialize<SlideDescription>(pool.ReadSlideInfo(path))
            ?? throw new InvalidDataException(Strings.WholeSlideEmptyDescription);
        if (description.Width < 1 || description.Height < 1)
            throw new InvalidDataException(Strings.Format(nameof(Strings.WholeSlideDimensionsFormat), description.Width, description.Height));

        var scale = Math.Min(1.0, (double)Math.Max(1, maxEdge) / Math.Max(description.Width, description.Height));
        return pool.ReadSlideRegion(path, new SlideRegion(
            0,
            0,
            description.Width,
            description.Height,
            Math.Max(1, (int)Math.Round(description.Width * scale)),
            Math.Max(1, (int)Math.Round(description.Height * scale))));
    }

    internal static TilePyramidInfo ToPyramid(string path, SlideDescription description)
    {
        if (description.Width is < 1 or > int.MaxValue || description.Height is < 1 or > int.MaxValue || description.Levels.Count == 0)
            throw new InvalidDataException(Strings.FormatPlural("WholeSlideDimensionsAndLevelsFormat",
                description.Levels.Count,
                description.Width,
                description.Height,
                description.Levels.Count));

        var width = (int)description.Width;
        var height = (int)description.Height;
        var maxLevel = (int)Math.Ceiling(Math.Log2(Math.Max(width, height)));
        // The coarsest level whose tiles the slide's smallest stored level can still serve within
        // the host's read limit; zooming out further keeps that level and shrinks it on screen.
        var coarsest = Math.Max(1, description.Levels.Max(level => level.Downsample));
        var tileEdge = TileService.DefaultTileSize + 2 * TileService.DefaultOverlap;
        var levelsBelow = (int)Math.Floor(Math.Log2(SlideHostReader.MaxReadEdge * coarsest / tileEdge));
        return new TilePyramidInfo(
            SourcePath: path,
            CacheDirectory: string.Empty,
            SourceWidth: width,
            SourceHeight: height,
            TileSize: TileService.DefaultTileSize,
            Overlap: TileService.DefaultOverlap,
            MaxLevel: maxLevel,
            TotalTiles: 0,
            MinLevel: Math.Clamp(maxLevel - levelsBelow, 0, maxLevel),
            SlideVendor: description.Vendor,
            SlideImages: description.AssociatedImages?.Select(image => image.Name).ToArray());
    }

    /// <summary>One tile from the decode host; a read that fails, or a host that dies, is an error tile.</summary>
    internal static TileLoadResult LoadTile(TilePyramidInfo pyramid, TileKey key)
    {
        if (TilePool is not { } pool)
            return new TileLoadResult(null, Strings.WholeSlideHostUnavailable);

        try
        {
            var pixels = pool.ReadSlideRegion(pyramid.SourcePath, TileService.GetSourceRegion(pyramid, key), DisplayTargetProfile());
            var bitmap = BitmapSource.Create(pixels.Width, pixels.Height, 96, 96, PixelFormats.Bgra32, null, pixels.Bgra, pixels.Width * 4);
            bitmap.Freeze();
            return new TileLoadResult(bitmap);
        }
        catch (Exception ex) when (ex is DecodeHostException or IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            LogSink.LogWarning(ex, "whole-slide: tile {Key} of {Path} failed", key, pyramid.SourcePath);
            return new TileLoadResult(null, ex.Message);
        }
    }
}

/// <summary>One of a whole slide's associated images, as the info panel shows it.</summary>
public sealed record SlideImage(string Name, string Caption, BitmapSource Image);
