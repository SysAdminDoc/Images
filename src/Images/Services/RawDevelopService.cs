using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageMagick;
using Images.Localization;

namespace Images.Services;

/// <summary>
/// Develops camera RAW files from their sensor data. LibRaw demosaics the file once into a
/// working picture (camera or auto white balance, sRGB primaries, 16 bits, no auto-brightening),
/// and the develop step then works on it in linear light. The adjustments window re-renders from
/// a screen-sized linear copy that is kept between slider moves; export develops the full-size
/// picture the same way. The RAW file is only ever read.
/// </summary>
/// <remarks>
/// At its neutral settings the develop step looks like the RAW does without one: LibRaw's
/// automatic brightening is worked out the way LibRaw does it, from the brightest 1 % of the
/// picture, and becomes the starting exposure. What LibRaw would have clipped to white stays in
/// the floating-point data, so a lower exposure or the highlights slider can bring it back.
/// </remarks>
public static class RawDevelopService
{
    public const string OperationKind = "develop";
    public const int DefaultPreviewEdge = 1600;

    // LibRaw counts the brightest pixels in 8,192 bins of its linear output and brightens until
    // this share of them is white (auto_bright_thr).
    private const int HistogramBins = 0x2000;
    private const double AutoBrightShare = 0.01;
    private const int RowsPerChunk = 64;
    private const int CachedCopies = 2;

    private static readonly object CacheSync = new();
    private static readonly LinkedList<WorkingCopy> Cache = new();

    // Every value LibRaw can write, decoded to linear light and to the bin LibRaw counts it in.
    private static readonly float[] LinearOfOutput = BuildLinearTable();
    private static readonly ushort[] BinOfOutput = BuildBinTable();
    private static readonly byte[] DisplayOfLinear = BuildDisplayTable();

    /// <summary>The enabled develop step of an edit stack, or null.</summary>
    public static RawDevelopPlan? FindPlan(IEnumerable<EditOperation> operations)
        => operations.FirstOrDefault(operation => operation.Enabled && IsDevelopKind(operation.Kind)) is { } develop
            ? ImageAdjustmentService.DevelopFromParameters(develop.Parameters)
            : null;

    public static bool IsDevelopKind(string? kind)
        => string.Equals(kind?.Trim(), OperationKind, StringComparison.OrdinalIgnoreCase);

    public static bool CanDevelop(string path)
        => SupportedImageFormats.IsRawExtension(Path.GetExtension(path));

    /// <summary>
    /// The develop step on a copy whose longer side is at most <paramref name="maxEdge"/>. The
    /// first call for a file and white balance demosaics it; later calls reuse that copy and
    /// only redo the arithmetic.
    /// </summary>
    public static BitmapSource RenderPreview(string path, RawDevelopPlan plan, int maxEdge = DefaultPreviewEdge)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (maxEdge <= 0)
            throw new ArgumentOutOfRangeException(nameof(maxEdge), Strings.RawDevelopInvalidPreviewSize);

        return Render(GetWorkingCopy(path, plan.WhiteBalance, maxEdge), plan);
    }

    /// <summary>
    /// The full-size picture as the edit stack's develop step makes it, for the viewer. Null when
    /// there is no enabled develop step, the file isn't a RAW or it turns out not to hold RAW
    /// data, so the viewer decodes it the usual way.
    /// </summary>
    public static ImageLoader.LoadResult? TryLoad(string path, IEnumerable<EditOperation> operations)
        => CanDevelop(path) && FindPlan(operations) is { } plan ? TryLoad(path, plan) : null;

    /// <summary>The full-size picture developed with <paramref name="plan"/>, or null when the file doesn't hold RAW data.</summary>
    public static ImageLoader.LoadResult? TryLoad(string path, RawDevelopPlan plan)
    {
        if (!CanDevelop(path))
            return null;

        using var image = ReadDeveloped(path, plan);
        if (image is null)
            return null;

        var bitmap = ImageLoader.MagickToBitmap(image);
        return new ImageLoader.LoadResult(bitmap, bitmap.PixelWidth, bitmap.PixelHeight, Strings.Format(nameof(Strings.RawDevelopDecoderFormat), plan.Label));
    }

    /// <summary>
    /// Develops the full-size picture from the RAW data: 16 bits a channel, upright, in LibRaw's
    /// output curve. Null when the file turns out not to hold RAW data (a JPEG with a RAW name).
    /// </summary>
    public static MagickImage? ReadDeveloped(string path, RawDevelopPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        var image = ViewDecoder.ReadRawForDevelop(path, plan.WhiteBalance);
        try
        {
            if (!MagickSafeReader.IsCameraRaw(image))
            {
                image.Dispose();
                return null;
            }

            KeepColourChannels(image);
            var tone = new RawDevelopTone(plan, BaselineGain(CountBins(image), (long)image.Width * image.Height));
            DevelopInPlace(image, tone);
            image.Depth = 16;
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    internal static void ClearCache()
    {
        lock (CacheSync)
            Cache.Clear();
    }

    /// <summary>
    /// LibRaw's automatic brightening: the gain that makes the brightest 1 % of some channel white,
    /// found the way LibRaw finds it in <paramref name="histogram"/> (three channels of 8,192 bins).
    /// </summary>
    internal static double BaselineGain(int[] histogram, long pixelCount)
    {
        var share = (long)(pixelCount * AutoBrightShare);
        var white = 0;
        for (var channel = 0; channel < 3; channel++)
        {
            long total = 0;
            var bin = HistogramBins;
            while (--bin > 32)
            {
                if ((total += histogram[channel * HistogramBins + bin]) > share)
                    break;
            }

            white = Math.Max(white, bin);
        }

        return HistogramBins / (double)white;
    }

    private static WorkingCopy GetWorkingCopy(string path, RawWhiteBalance whiteBalance, int maxEdge)
    {
        var file = new FileInfo(Path.GetFullPath(path));
        if (!file.Exists)
            throw new FileNotFoundException(Strings.Format(nameof(Strings.ImageLoaderFileMissingFormat), file.Name), file.FullName);

        var key = new WorkingCopyKey(file.FullName.ToUpperInvariant(), file.Length, file.LastWriteTimeUtc, whiteBalance, maxEdge);
        lock (CacheSync)
        {
            for (var node = Cache.First; node is not null; node = node.Next)
            {
                if (node.Value.Key != key)
                    continue;

                Cache.Remove(node);
                Cache.AddFirst(node);
                return node.Value;
            }
        }

        var copy = BuildWorkingCopy(file.FullName, key);
        lock (CacheSync)
        {
            Cache.AddFirst(copy);
            while (Cache.Count > CachedCopies)
                Cache.RemoveLast();
        }

        return copy;
    }

    /// <summary>
    /// Demosaics the RAW and averages it down to the preview size in linear light, counting the
    /// full-size picture for the brightening on the way, so preview and export start alike.
    /// </summary>
    private static WorkingCopy BuildWorkingCopy(string path, WorkingCopyKey key)
    {
        using var image = ViewDecoder.ReadRawForDevelop(path, key.WhiteBalance);
        if (!MagickSafeReader.IsCameraRaw(image))
            throw new InvalidOperationException(Strings.Format(nameof(Strings.RawDevelopNotRawFormat), Path.GetFileName(path)));

        KeepColourChannels(image);
        var width = (int)image.Width;
        var height = (int)image.Height;
        var channels = (int)image.ChannelCount;
        var factor = Math.Max(1, (int)Math.Ceiling(Math.Max(width, height) / (double)key.MaxEdge));
        var copyWidth = Math.Max(1, width / factor);
        var copyHeight = Math.Max(1, height / factor);
        var linear = new float[copyWidth * copyHeight * 3];
        var histogram = new int[3 * HistogramBins];
        var chunkRows = factor * Math.Max(1, RowsPerChunk / factor);
        var weight = 1f / (factor * factor);

        using var pixels = image.GetPixelsUnsafe();
        for (var top = 0; top < height; top += chunkRows)
        {
            var rows = Math.Min(chunkRows, height - top);
            var area = pixels.GetArea(0, top, (uint)width, (uint)rows)
                       ?? throw new InvalidOperationException(Strings.RawDevelopNoPixels);
            var bands = (rows + factor - 1) / factor;
            Parallel.For(
                0,
                bands,
                () => new int[3 * HistogramBins],
                (band, _, counts) =>
                {
                    var first = band * factor;
                    var last = Math.Min(rows, first + factor);
                    var copyRow = (top + first) / factor;
                    var sums = copyRow < copyHeight ? new float[copyWidth * 3] : null;
                    for (var row = first; row < last; row++)
                    {
                        var offset = row * width * channels;
                        for (var x = 0; x < width; x++, offset += channels)
                        {
                            var column = x / factor;
                            for (var channel = 0; channel < 3; channel++)
                            {
                                var output = ToOutputValue(area[offset + channel]);
                                counts[channel * HistogramBins + BinOfOutput[output]]++;
                                if (sums is not null && column < copyWidth)
                                    sums[column * 3 + channel] += LinearOfOutput[output];
                            }
                        }
                    }

                    if (sums is not null)
                    {
                        var target = copyRow * copyWidth * 3;
                        for (var i = 0; i < sums.Length; i++)
                            linear[target + i] = sums[i] * weight;
                    }

                    return counts;
                },
                counts =>
                {
                    lock (histogram)
                    {
                        for (var i = 0; i < counts.Length; i++)
                            histogram[i] += counts[i];
                    }
                });
        }

        return new WorkingCopy(key, copyWidth, copyHeight, linear, BaselineGain(histogram, (long)width * height));
    }

    private static BitmapSource Render(WorkingCopy copy, RawDevelopPlan plan)
    {
        var tone = new RawDevelopTone(plan, copy.BaselineGain);
        var stride = copy.Width * 4;
        var bgra = new byte[stride * copy.Height];
        var linear = copy.Linear;
        Parallel.For(0, copy.Height, y =>
        {
            var source = y * copy.Width * 3;
            var target = y * stride;
            for (var x = 0; x < copy.Width; x++, source += 3, target += 4)
            {
                var red = linear[source];
                var green = linear[source + 1];
                var blue = linear[source + 2];
                tone.Apply(ref red, ref green, ref blue);
                bgra[target] = ToDisplay(blue);
                bgra[target + 1] = ToDisplay(green);
                bgra[target + 2] = ToDisplay(red);
                bgra[target + 3] = 255;
            }
        });

        var bitmap = BitmapSource.Create(copy.Width, copy.Height, 96, 96, PixelFormats.Bgra32, null, bgra, stride);
        bitmap.Freeze();
        return bitmap;
    }

    private static int[] CountBins(MagickImage image)
    {
        var width = (int)image.Width;
        var height = (int)image.Height;
        var channels = (int)image.ChannelCount;
        var histogram = new int[3 * HistogramBins];
        using var pixels = image.GetPixelsUnsafe();
        for (var top = 0; top < height; top += RowsPerChunk)
        {
            var rows = Math.Min(RowsPerChunk, height - top);
            var area = pixels.GetArea(0, top, (uint)width, (uint)rows)
                       ?? throw new InvalidOperationException(Strings.RawDevelopNoPixels);
            Parallel.For(
                0,
                rows,
                () => new int[3 * HistogramBins],
                (row, _, counts) =>
                {
                    var offset = row * width * channels;
                    for (var x = 0; x < width; x++, offset += channels)
                    {
                        for (var channel = 0; channel < 3; channel++)
                            counts[channel * HistogramBins + BinOfOutput[ToOutputValue(area[offset + channel])]]++;
                    }

                    return counts;
                },
                counts =>
                {
                    lock (histogram)
                    {
                        for (var i = 0; i < counts.Length; i++)
                            histogram[i] += counts[i];
                    }
                });
        }

        return histogram;
    }

    private static void DevelopInPlace(MagickImage image, RawDevelopTone tone)
    {
        var width = (int)image.Width;
        var height = (int)image.Height;
        var channels = (int)image.ChannelCount;
        using var pixels = image.GetPixelsUnsafe();
        for (var top = 0; top < height; top += RowsPerChunk)
        {
            var rows = Math.Min(RowsPerChunk, height - top);
            var area = pixels.GetArea(0, top, (uint)width, (uint)rows)
                       ?? throw new InvalidOperationException(Strings.RawDevelopNoPixels);
            Parallel.For(0, rows, row =>
            {
                var offset = row * width * channels;
                for (var x = 0; x < width; x++, offset += channels)
                {
                    var red = LinearOfOutput[ToOutputValue(area[offset])];
                    var green = LinearOfOutput[ToOutputValue(area[offset + 1])];
                    var blue = LinearOfOutput[ToOutputValue(area[offset + 2])];
                    tone.Apply(ref red, ref green, ref blue);
                    area[offset] = ToOutputQuantum(red);
                    area[offset + 1] = ToOutputQuantum(green);
                    area[offset + 2] = ToOutputQuantum(blue);
                }
            });
            pixels.SetArea(0, top, (uint)width, (uint)rows, area);
        }
    }

    // Monochrome sensors come out grey, and nothing a RAW holds needs an alpha channel.
    private static void KeepColourChannels(MagickImage image)
    {
        if (image.HasAlpha)
            image.Alpha(AlphaAction.Off);
        if (image.ChannelCount < 3)
            image.ColorType = ColorType.TrueColor;
    }

    private static int ToOutputValue(float quantum)
        => quantum <= 0 ? 0 : quantum >= 65535 ? 65535 : (int)(quantum + 0.5f);

    private static float ToOutputQuantum(float linear)
        => linear <= 0 ? 0 : linear >= 1 ? 65535 : (float)Math.Min(65535, 65536 * LibRawCurve.Encode(linear));

    private static byte ToDisplay(float linear)
        => linear <= 0 ? (byte)0 : linear >= 1 ? (byte)255 : DisplayOfLinear[(int)(linear * 65535 + 0.5f)];

    // LibRaw writes floor(65536 * curve(linear)); the middle of each step is the best guess back.
    private static float[] BuildLinearTable()
    {
        var table = new float[65536];
        for (var value = 0; value < table.Length; value++)
            table[value] = (float)LibRawCurve.Decode((value + 0.5) / 65536);
        return table;
    }

    private static ushort[] BuildBinTable()
    {
        var table = new ushort[65536];
        for (var value = 0; value < table.Length; value++)
            table[value] = (ushort)Math.Min(HistogramBins - 1, (int)(LibRawCurve.Decode((value + 0.5) / 65536) * HistogramBins));
        return table;
    }

    private static byte[] BuildDisplayTable()
    {
        var table = new byte[65536];
        for (var value = 0; value < table.Length; value++)
            table[value] = (byte)Math.Round(Math.Clamp(LibRawCurve.Encode(value / 65535.0), 0, 1) * 255);
        return table;
    }

    private readonly record struct WorkingCopyKey(
        string Path,
        long Length,
        DateTime LastWriteUtc,
        RawWhiteBalance WhiteBalance,
        int MaxEdge);

    private sealed record WorkingCopy(WorkingCopyKey Key, int Width, int Height, float[] Linear, double BaselineGain);
}

/// <summary>
/// The curve LibRaw puts its 16-bit output through by default: BT.709's, a power of 0.45 with a
/// straight toe of slope 4.5, joined where LibRaw's own solver joins them.
/// </summary>
internal static class LibRawCurve
{
    private const double Power = 0.45;
    private const double ToeSlope = 4.5;
    private static readonly (double EncodedKnee, double LinearKnee, double Offset) Joint = Solve();

    public static double Encode(double linear)
        => linear < Joint.LinearKnee
            ? linear * ToeSlope
            : Math.Pow(linear, Power) * (1 + Joint.Offset) - Joint.Offset;

    public static double Decode(double encoded)
        => encoded < Joint.EncodedKnee
            ? encoded / ToeSlope
            : Math.Pow((encoded + Joint.Offset) / (1 + Joint.Offset), 1 / Power);

    // gamma_curve() in LibRaw: bisects for the point where the line and the power curve meet.
    private static (double, double, double) Solve()
    {
        double low = 0, high = 1;
        var knee = 0.0;
        for (var i = 0; i < 48; i++)
        {
            knee = (low + high) / 2;
            if ((Math.Pow(knee / ToeSlope, -Power) - 1) / Power - 1 / knee > -1)
                high = knee;
            else
                low = knee;
        }

        return (knee, knee / ToeSlope, knee * (1 / Power - 1));
    }
}
