using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using ImageMagick;

namespace Images.Services;

/// <summary>One level of a whole-slide image, as OpenSlide stores it.</summary>
public sealed record SlideLevel(long Width, long Height, double Downsample);

/// <summary>What the decode host reports about a whole-slide image before any pixel is read.</summary>
public sealed record SlideDescription(string Vendor, long Width, long Height, IReadOnlyList<SlideLevel> Levels, string OpenSlideVersion);

/// <summary>
/// A rectangle of a slide in full-resolution pixels, and the size it should arrive at. The host
/// reads it from the stored level closest to that scale, so no request reads the whole slide.
/// </summary>
public readonly record struct SlideRegion(long X, long Y, long Width, long Height, int OutputWidth, int OutputHeight);

/// <summary>
/// The decode host's side of the OpenSlide Lab Pack. It opens slides with OpenSlide, keeps the
/// last two open between tile requests (opening a slide parses its whole directory), and closes
/// them after a short pause so the viewer can rename or delete the file again.
/// </summary>
internal static class SlideHostReader
{
    /// <summary>The largest edge read from a stored level for one request: 64 MB of pixels.</summary>
    public const int MaxReadEdge = 4096;
    public const int MaxOutputEdge = 1024;
    private const int MaxOpenSlides = 2;
    private static readonly TimeSpan IdleClose = TimeSpan.FromSeconds(2);

    private static readonly object Sync = new();
    private static readonly List<OpenSlide> Slides = [];
    private static readonly Timer IdleTimer = new(_ => CloseIdle());

    private sealed class OpenSlide(string path, long length, DateTime writeTimeUtc, IntPtr handle)
    {
        public string Path { get; } = path;
        public long Length { get; } = length;
        public DateTime WriteTimeUtc { get; } = writeTimeUtc;
        public IntPtr Handle { get; } = handle;
        public DateTime LastUsedUtc { get; set; } = DateTime.UtcNow;
    }

    public static string Describe(string path)
    {
        var library = OpenSlideLibrary.Load();
        lock (Sync)
        {
            var slide = Acquire(library, path);
            var levels = new List<SlideLevel>();
            var count = library.LevelCount(slide.Handle);
            for (var level = 0; level < count; level++)
            {
                var (width, height) = library.Dimensions(slide.Handle, level);
                levels.Add(new SlideLevel(width, height, library.Downsample(slide.Handle, level)));
            }

            var (fullWidth, fullHeight) = library.Level0Dimensions(slide.Handle);
            ThrowIfFailed(library, slide);
            var vendor = library.PropertyValue(slide.Handle, "openslide.vendor") ?? "unknown";
            return JsonSerializer.Serialize(new SlideDescription(vendor, fullWidth, fullHeight, levels, library.VersionText));
        }
    }

    /// <summary>The region as straight BGRA over white, top row first.</summary>
    public static (int Width, int Height, byte[] Bgra) ReadRegion(string path, SlideRegion region)
    {
        if (region.X < 0 || region.Y < 0 || region.Width < 1 || region.Height < 1 ||
            region.OutputWidth is < 1 or > MaxOutputEdge || region.OutputHeight is < 1 or > MaxOutputEdge)
            throw new ArgumentOutOfRangeException(nameof(region), $"The slide region {region} is out of range.");

        var library = OpenSlideLibrary.Load();
        uint[] argb;
        long readWidth, readHeight;
        lock (Sync)
        {
            var slide = Acquire(library, path);
            var downsample = Math.Max((double)region.Width / region.OutputWidth, (double)region.Height / region.OutputHeight);
            var level = Math.Max(0, library.BestLevelForDownsample(slide.Handle, downsample));
            var levelDownsample = library.Downsample(slide.Handle, level);
            ThrowIfFailed(library, slide);

            readWidth = Math.Max(1, (long)Math.Ceiling(region.Width / levelDownsample - 1e-9));
            readHeight = Math.Max(1, (long)Math.Ceiling(region.Height / levelDownsample - 1e-9));
            if (readWidth > MaxReadEdge || readHeight > MaxReadEdge)
                throw new InvalidOperationException(
                    $"The slide has no level close enough to this zoom: one tile would need {readWidth} x {readHeight} pixels.");

            argb = new uint[readWidth * readHeight];
            library.ReadRegion(slide.Handle, argb, region.X, region.Y, level, readWidth, readHeight);
            ThrowIfFailed(library, slide);
        }

        var bgra = OverWhite(argb);
        if (readWidth == region.OutputWidth && readHeight == region.OutputHeight)
            return (region.OutputWidth, region.OutputHeight, bgra);

        CodecRuntime.Configure();
        using var image = new MagickImage();
        image.ReadPixels(bgra, new PixelReadSettings((uint)readWidth, (uint)readHeight, StorageType.Char, PixelMapping.BGRA));
        image.Resize(new MagickGeometry((uint)region.OutputWidth, (uint)region.OutputHeight) { IgnoreAspectRatio = true });
        using var pixels = image.GetPixels();
        var resized = pixels.ToByteArray(PixelMapping.BGRA) ?? throw new InvalidDataException("The resized slide region has no pixels.");
        return ((int)image.Width, (int)image.Height, resized);
    }

    // OpenSlide hands out premultiplied ARGB; areas outside the scan are transparent. Over white,
    // the colour of a premultiplied pixel is its value plus the uncovered part of white.
    private static byte[] OverWhite(uint[] argb)
    {
        var bytes = MemoryMarshal.AsBytes(argb.AsSpan()).ToArray();
        for (var i = 0; i < bytes.Length; i += 4)
        {
            var uncovered = 255 - bytes[i + 3];
            if (uncovered == 0) continue;
            bytes[i] = (byte)Math.Min(255, bytes[i] + uncovered);
            bytes[i + 1] = (byte)Math.Min(255, bytes[i + 1] + uncovered);
            bytes[i + 2] = (byte)Math.Min(255, bytes[i + 2] + uncovered);
            bytes[i + 3] = 255;
        }

        return bytes;
    }

    private static OpenSlide Acquire(OpenSlideLibrary library, string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists)
            throw new FileNotFoundException("The slide does not exist.", path);

        var existing = Slides.FirstOrDefault(slide => string.Equals(slide.Path, file.FullName, StringComparison.OrdinalIgnoreCase));
        if (existing is not null && (existing.Length != file.Length || existing.WriteTimeUtc != file.LastWriteTimeUtc))
        {
            Slides.Remove(existing);
            library.Close(existing.Handle);
            existing = null;
        }

        if (existing is null)
        {
            var handle = library.Open(file.FullName);
            if (handle == IntPtr.Zero)
                throw new NotSupportedException("OpenSlide does not recognize this file.");

            existing = new OpenSlide(file.FullName, file.Length, file.LastWriteTimeUtc, handle);
            if (library.Error(handle) is { } error)
            {
                library.Close(handle);
                throw new InvalidDataException(error);
            }

            Slides.Add(existing);
            while (Slides.Count > MaxOpenSlides)
            {
                library.Close(Slides[0].Handle);
                Slides.RemoveAt(0);
            }
        }

        existing.LastUsedUtc = DateTime.UtcNow;
        IdleTimer.Change(IdleClose, Timeout.InfiniteTimeSpan);
        return existing;
    }

    // A slide in error state stays that way, so it is closed and opened afresh next time.
    private static void ThrowIfFailed(OpenSlideLibrary library, OpenSlide slide)
    {
        if (library.Error(slide.Handle) is not { } error)
            return;

        Slides.Remove(slide);
        library.Close(slide.Handle);
        throw new InvalidDataException(error);
    }

    private static void CloseIdle()
    {
        lock (Sync)
        {
            if (Slides.Count == 0)
                return;

            var library = OpenSlideLibrary.Load();
            var cutoff = DateTime.UtcNow - IdleClose;
            foreach (var slide in Slides.Where(slide => slide.LastUsedUtc <= cutoff).ToList())
            {
                library.Close(slide.Handle);
                Slides.Remove(slide);
            }

            if (Slides.Count > 0)
                IdleTimer.Change(IdleClose, Timeout.InfiniteTimeSpan);
        }
    }
}
