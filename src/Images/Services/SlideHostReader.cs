using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using ImageMagick;
using Images.Localization;

namespace Images.Services;

/// <summary>One level of a whole-slide image, as OpenSlide stores it.</summary>
public sealed record SlideLevel(long Width, long Height, double Downsample);

/// <summary>One of a slide's associated images: the label, the macro photo of the glass, a thumbnail and the like.</summary>
public sealed record SlideAssociatedImage(string Name, long Width, long Height);

/// <summary>
/// What the decode host reports about a whole-slide image before any pixel is read.
/// <see cref="IccProfileName"/> is null when the slide has no usable ICC profile, and the
/// profile's description (possibly empty) when it has one.
/// </summary>
public sealed record SlideDescription(
    string Vendor,
    long Width,
    long Height,
    IReadOnlyList<SlideLevel> Levels,
    string OpenSlideVersion,
    string? IccProfileName = null,
    IReadOnlyList<SlideAssociatedImage>? AssociatedImages = null);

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
    private static readonly Lazy<byte[]> SrgbProfile = new(() => ColorProfiles.SRGB.ToByteArray());

    /// <summary>The sRGB profile the viewer names as a tile's target; the host leaves untagged pixels alone for it.</summary>
    internal static byte[] SrgbProfileBytes => SrgbProfile.Value;

    private sealed class OpenSlide(string path, long length, DateTime writeTimeUtc, IntPtr handle)
    {
        public string Path { get; } = path;
        public long Length { get; } = length;
        public DateTime WriteTimeUtc { get; } = writeTimeUtc;
        public IntPtr Handle { get; } = handle;
        public DateTime LastUsedUtc { get; set; } = DateTime.UtcNow;
        public bool IccRead { get; set; }
        public byte[]? Icc { get; set; }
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
            var vendor = library.PropertyValue(slide.Handle, "openslide.vendor") ?? Strings.CodecUnknown;
            var icc = SlideIcc(library, slide);
            var associated = new List<SlideAssociatedImage>();
            foreach (var name in library.AssociatedImageNames(slide.Handle))
            {
                var (width, height) = library.AssociatedImageDimensions(slide.Handle, name);
                if (width > 0 && height > 0)
                    associated.Add(new SlideAssociatedImage(name, width, height));
            }

            ThrowIfFailed(library, slide);
            var iccName = icc is null ? null : new ColorProfile(icc).Description ?? "";
            return JsonSerializer.Serialize(new SlideDescription(vendor, fullWidth, fullHeight, levels, library.VersionText, iccName, associated));
        }
    }

    /// <summary>
    /// The region as straight BGRA over white, top row first. With <paramref name="target"/>, the
    /// pixels are converted from the slide's ICC profile, or from sRGB when it has none, to that profile.
    /// </summary>
    public static (int Width, int Height, byte[] Bgra) ReadRegion(string path, SlideRegion region, byte[]? target = null)
    {
        if (region.X < 0 || region.Y < 0 || region.Width < 1 || region.Height < 1 ||
            region.OutputWidth is < 1 or > MaxOutputEdge || region.OutputHeight is < 1 or > MaxOutputEdge)
            throw new ArgumentOutOfRangeException(nameof(region), Strings.Format(nameof(Strings.SlideHostRegionOutOfRangeFormat), region));

        var library = OpenSlideLibrary.Load();
        uint[] argb;
        long readWidth, readHeight;
        byte[]? source = null;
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
                    Strings.Format(nameof(Strings.SlideHostNoLevelFormat), readWidth, readHeight));

            argb = new uint[readWidth * readHeight];
            library.ReadRegion(slide.Handle, argb, region.X, region.Y, level, readWidth, readHeight);
            ThrowIfFailed(library, slide);
            if (target is not null)
                source = SlideIcc(library, slide);
        }

        return Finish(OverWhite(argb), readWidth, readHeight, region.OutputWidth, region.OutputHeight, source, target);
    }

    /// <summary>
    /// One associated image (label, macro, thumbnail and the like) as straight BGRA over white, shrunk
    /// to fit <paramref name="maxEdge"/>, and with <paramref name="target"/> converted like a region.
    /// </summary>
    public static (int Width, int Height, byte[] Bgra) ReadAssociated(string path, string name, int maxEdge, byte[]? target = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEdge, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxEdge, DecodeHostPool.MaxEdge);

        var library = OpenSlideLibrary.Load();
        uint[] argb;
        long width, height;
        byte[]? source = null;
        lock (Sync)
        {
            var slide = Acquire(library, path);
            if (!library.AssociatedImageNames(slide.Handle).Contains(name, StringComparer.Ordinal))
                throw new ArgumentException(Strings.Format(nameof(Strings.SlideHostMissingImageFormat), name), nameof(name));

            (width, height) = library.AssociatedImageDimensions(slide.Handle, name);
            ThrowIfFailed(library, slide);
            if (width < 1 || height < 1 || width * height > (long)MaxReadEdge * MaxReadEdge)
                throw new InvalidDataException(Strings.Format(nameof(Strings.SlideHostImageDimensionsFormat), name, width, height));

            argb = new uint[width * height];
            library.ReadAssociatedImage(slide.Handle, name, argb);
            if (target is not null)
                source = Usable(library.AssociatedImageIccProfile(slide.Handle, name));
            ThrowIfFailed(library, slide);
        }

        var scale = Math.Min(1.0, (double)maxEdge / Math.Max(width, height));
        var outputWidth = Math.Max(1, (int)Math.Round(width * scale));
        var outputHeight = Math.Max(1, (int)Math.Round(height * scale));
        return Finish(OverWhite(argb), width, height, outputWidth, outputHeight, source, target);
    }

    // Resizes, then converts colour in ImageMagick if asked. Untagged pixels are read as sRGB, so
    // only a monitor profile changes them.
    private static (int Width, int Height, byte[] Bgra) Finish(
        byte[] bgra, long width, long height, int outputWidth, int outputHeight, byte[]? source, byte[]? target)
    {
        if (width != outputWidth || height != outputHeight)
            bgra = Resample(bgra, (int)width, (int)height, outputWidth, outputHeight);
        if (target is null || (source is null && target.AsSpan().SequenceEqual(SrgbProfile.Value)))
            return (outputWidth, outputHeight, bgra);

        CodecRuntime.Configure();
        using var image = new MagickImage();
        image.ReadPixels(bgra, new PixelReadSettings((uint)outputWidth, (uint)outputHeight, StorageType.Char, PixelMapping.BGRA));
        image.TransformColorSpace(source is null ? ColorProfiles.SRGB : new ColorProfile(source), new ColorProfile(target));
        using var pixels = image.GetPixels();
        var result = pixels.ToByteArray(PixelMapping.BGRA) ?? throw new InvalidDataException(Strings.SlideHostNoPixels);
        return (outputWidth, outputHeight, result);
    }

    /// <summary>
    /// Area average: each output pixel is the mean of the source pixels it covers, the edge ones
    /// weighted by how much of them it covers. Between stored levels a tile shrinks by 1 to 4 times,
    /// where this matches a filtered resize without ringing at a fraction of ImageMagick's cost.
    /// </summary>
    internal static byte[] Resample(byte[] bgra, int width, int height, int outputWidth, int outputHeight)
    {
        var columns = Coverage(width, outputWidth);
        var rows = Coverage(height, outputHeight);
        var across = new float[outputWidth * height * 4];
        for (var y = 0; y < height; y++)
        {
            var sourceRow = y * width * 4;
            var targetRow = y * outputWidth * 4;
            for (var x = 0; x < outputWidth; x++)
            {
                var (start, weights) = columns[x];
                float b = 0, g = 0, r = 0, a = 0;
                for (var k = 0; k < weights.Length; k++)
                {
                    var i = sourceRow + (start + k) * 4;
                    var weight = weights[k];
                    b += bgra[i] * weight;
                    g += bgra[i + 1] * weight;
                    r += bgra[i + 2] * weight;
                    a += bgra[i + 3] * weight;
                }

                var o = targetRow + x * 4;
                (across[o], across[o + 1], across[o + 2], across[o + 3]) = (b, g, r, a);
            }
        }

        var stride = outputWidth * 4;
        var output = new byte[stride * outputHeight];
        for (var y = 0; y < outputHeight; y++)
        {
            var (start, weights) = rows[y];
            for (var x = 0; x < stride; x++)
            {
                var sum = 0f;
                for (var k = 0; k < weights.Length; k++)
                    sum += across[(start + k) * stride + x] * weights[k];
                output[y * stride + x] = (byte)Math.Clamp((int)(sum + 0.5f), 0, 255);
            }
        }

        return output;
    }

    // For each output pixel, the first source pixel it touches and the share of it each source pixel from there holds.
    private static (int Start, float[] Weights)[] Coverage(int source, int output)
    {
        var scale = (double)source / output;
        var spans = new (int Start, float[] Weights)[output];
        for (var o = 0; o < output; o++)
        {
            var from = o * scale;
            var to = Math.Min(source, (o + 1) * scale);
            var start = Math.Min(source - 1, (int)Math.Floor(from));
            var end = Math.Max(start + 1, Math.Min(source, (int)Math.Ceiling(to)));
            var weights = new float[end - start];
            for (var s = start; s < end; s++)
                weights[s - start] = (float)(Math.Max(0, Math.Min(s + 1, to) - Math.Max(s, from)) / scale);
            spans[o] = (start, weights);
        }

        return spans;
    }

    // Read once per open slide.
    private static byte[]? SlideIcc(OpenSlideLibrary library, OpenSlide slide)
    {
        if (!slide.IccRead)
        {
            slide.Icc = Usable(library.IccProfile(slide.Handle));
            slide.IccRead = true;
            ThrowIfFailed(library, slide);
        }

        return slide.Icc;
    }

    // A profile ImageMagick can't convert from is dropped, so the slide still shows its stored
    // colours instead of failing every tile.
    private static byte[]? Usable(byte[]? profile)
    {
        if (profile is null)
            return null;

        CodecRuntime.Configure();
        try
        {
            using var probe = new MagickImage(MagickColors.White, 1, 1);
            probe.TransformColorSpace(new ColorProfile(profile), ColorProfiles.SRGB);
            return profile;
        }
        catch (MagickException ex)
        {
            Console.Error.WriteLine($"Ignoring a slide ICC profile ImageMagick can't use: {ex.Message}");
            return null;
        }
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
            throw new FileNotFoundException(Strings.SlideHostFileMissing, path);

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
                throw new NotSupportedException(Strings.SlideHostUnrecognized);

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
