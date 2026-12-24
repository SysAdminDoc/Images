using System.IO;
using System.Text.Json;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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
    private static readonly ILogger LogSink = Log.Get("Images.WholeSlide");
    private static volatile bool _enabled;
    private static DecodeHostPool? _poolOverride;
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

    public static bool IsSlideExtension(string extension) => SlideExtensionSet.Contains(extension);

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
        if (!Enabled || (!slideOnly && !TiledTiffExtensionSet.Contains(extension)))
            return null;

        Interlocked.Increment(ref _openAttempts);
        if (Pool is not { } pool || !IsStaged(pool))
        {
            return slideOnly
                ? throw new InvalidOperationException(
                    $"'{Path.GetFileName(path)}' is a whole-slide image. Run scripts\\Prepare-OpenSlideBundle.ps1 to install the OpenSlide Lab Pack.")
                : null;
        }

        SlideDescription description;
        try
        {
            description = JsonSerializer.Deserialize<SlideDescription>(pool.ReadSlideInfo(path))
                ?? throw new InvalidDataException("The decode host sent an empty slide description.");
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
            $"OpenSlide Lab Pack ({description.Vendor}, {description.Levels.Count} stored levels, tiles read in the decode host)");
    }

    /// <summary>
    /// The whole slide at no more than <paramref name="maxEdge"/> pixels, read in the decode host from
    /// the smallest stored level that covers it, or null when the file isn't a slide-only format or
    /// the Lab Pack is off or not staged. A slide never goes to the picture decoder for a thumbnail:
    /// ImageMagick refuses an edge past 32,768 pixels.
    /// </summary>
    internal static DecodedPixels? TryReadThumbnail(DecodeHostPool pool, string path, int maxEdge)
        => Enabled && IsSlideExtension(Path.GetExtension(path)) && IsStaged(pool)
            ? ReadThumbnail(pool, path, maxEdge)
            : null;

    /// <summary>
    /// A thumbnail for a .tif or .tiff that the picture decoder couldn't read, if OpenSlide reads it
    /// as a tiled slide; otherwise null, and the decoder's error stands.
    /// </summary>
    internal static DecodedPixels? TryReadTiledTiffThumbnail(DecodeHostPool pool, string path, int maxEdge)
    {
        if (!Enabled || !TiledTiffExtensionSet.Contains(Path.GetExtension(path)) || !IsStaged(pool))
            return null;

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
            ?? throw new InvalidDataException("The decode host sent an empty slide description.");
        if (description.Width < 1 || description.Height < 1)
            throw new InvalidDataException($"The slide reports {description.Width} x {description.Height} pixels.");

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
            throw new InvalidDataException($"The slide reports {description.Width} x {description.Height} pixels in {description.Levels.Count} levels.");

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
            SlideVendor: description.Vendor);
    }

    /// <summary>One tile from the decode host; a read that fails, or a host that dies, is an error tile.</summary>
    internal static TileLoadResult LoadTile(TilePyramidInfo pyramid, TileKey key)
    {
        if (Pool is not { } pool)
            return new TileLoadResult(null, "The decode host isn't available.");

        try
        {
            var pixels = pool.ReadSlideRegion(pyramid.SourcePath, TileService.GetSourceRegion(pyramid, key));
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
