using System.Buffers.Binary;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageMagick;

namespace Images.Services;

/// <summary>
/// Read-only detection of HDR gain maps (Google Ultra HDR, Adobe/ISO <c>hdrgm</c> metadata,
/// Apple HDR gain maps, and ISO 21496-1). Windows WIC silently ignores these, so the viewer
/// surfaces their presence, flavor, and content-boost range in the metadata panel. This is a
/// pure inspector: it never writes, decodes HDR, or fetches anything.
/// </summary>
public static partial class GainMapInspectionService
{
    // Gain-map metadata lives in ASCII XMP packets and container/aux markers near the start of a
    // file plus, for Ultra HDR, in the embedded gain-map image's XMP later in the byte stream.
    // Phone HDR stills are small; cap the scan so a pathological large file cannot be fully read.
    private const int MaxScanBytes = 32 * 1024 * 1024;

    private const string HdrgmNamespace = "ns.adobe.com/hdr-gain-map";
    private const string AppleAuxMarker = "apple:photo:2020:aux:hdrgainmap";
    private const string IsoMarker = "iso:ts:21496";

    public static GainMapInspection Inspect(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return GainMapInspection.Absent;

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = (int)Math.Min(stream.Length, MaxScanBytes);
            var buffer = new byte[length];
            var read = ReadFully(stream, buffer);
            return Inspect(buffer.AsSpan(0, read));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return GainMapInspection.Absent;
        }
    }

    /// <summary>Inspects an already-loaded byte window. Exposed for testing.</summary>
    public static GainMapInspection Inspect(ReadOnlySpan<byte> bytes)
    {
        // ISO-8859-1 keeps every byte a single char so ASCII markers survive an otherwise binary
        // stream without throwing on invalid UTF-8 sequences.
        var text = Latin1.GetString(bytes);

        var appleGainMap = text.Contains(AppleAuxMarker, StringComparison.OrdinalIgnoreCase);
        var isoGainMap = text.Contains(IsoMarker, StringComparison.OrdinalIgnoreCase);
        var hasHdrgm = text.Contains(HdrgmNamespace, StringComparison.OrdinalIgnoreCase);
        var hasMultiPicture = ContainsMultiPictureFormat(bytes);
        var container = GainMapIsoMetadata.FindInContainer(bytes);

        if (!appleGainMap && !isoGainMap && !hasHdrgm && !container.Found)
            return GainMapInspection.Absent;

        var flavor = appleGainMap
            ? GainMapFlavor.AppleGainMap
            : isoGainMap || container.Found
                ? GainMapFlavor.Iso21496
                : hasMultiPicture
                    ? GainMapFlavor.UltraHdr
                    : GainMapFlavor.GainMapMetadata;

        // The ISO 21496-1 numbers win over Adobe's hdrgm XMP when a file has both, as Android's
        // Ultra HDR format asks.
        var iso = container.Range ?? (isoGainMap ? GainMapIsoMetadata.FindInJpeg(bytes) : null);
        var version = ReadFirst(text, VersionPattern());
        var minBoost = iso?.MinBoostStops ?? ReadExtreme(text, GainMapMinPattern(), max: false);
        var maxBoost = iso?.MaxBoostStops ?? ReadExtreme(text, GainMapMaxPattern(), max: true);
        var capacityMin = iso?.HdrCapacityMinStops ?? ReadExtreme(text, HdrCapacityMinPattern(), max: false);
        var capacityMax = iso?.HdrCapacityMaxStops ?? ReadExtreme(text, HdrCapacityMaxPattern(), max: true);

        return new GainMapInspection(
            Present: true,
            Flavor: flavor,
            MinBoostStops: minBoost,
            MaxBoostStops: maxBoost,
            HdrCapacityMinStops: capacityMin,
            HdrCapacityMaxStops: capacityMax,
            Version: version,
            HasMultiPictureImage: hasMultiPicture);
    }

    /// <summary>
    /// True when the gain map is a picture this app can pull out: a JPEG whose Multi-Picture
    /// directory lists it (Ultra HDR, Apple and ISO 21496-1 JPEGs). HEIF auxiliary maps aren't.
    /// </summary>
    public static bool CanExtract(GainMapInspection inspection, string? path)
        => inspection is { Present: true, HasMultiPictureImage: true } &&
           IsJpeg(Path.GetExtension(path ?? string.Empty));

    /// <summary>Decodes the gain map image as a frozen 8-bit grayscale bitmap, or null when there isn't one.</summary>
    public static BitmapSource? ExtractGainMap(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !IsJpeg(Path.GetExtension(path)) || !File.Exists(path))
            return null;

        byte[] buffer;
        int read;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        {
            buffer = new byte[(int)Math.Min(stream.Length, MaxScanBytes)];
            read = ReadFully(stream, buffer);
        }

        if (FindSecondaryJpeg(buffer.AsSpan(0, read)) is not { } found)
            return null;

        // Through Magick.NET so the app's decoder policy and the WIC JPEG floor both still apply.
        using var gainMapBytes = new MemoryStream(buffer, found.Start, found.Length, writable: false);
        using var gainMap = MagickSafeReader.Read(gainMapBytes, ".jpg");
        gainMap.Grayscale();
        var width = (int)gainMap.Width;
        var height = (int)gainMap.Height;
        var pixels = gainMap.GetPixels().ToByteArray("R");
        if (pixels is null || pixels.Length < width * height)
            return null;

        var bitmap = BitmapSource.Create(width, height, 96, 96, PixelFormats.Gray8, null, pixels, width);
        bitmap.Freeze();
        return bitmap;
    }

    /// <summary>
    /// Finds the second picture in a JPEG's APP2 Multi-Picture (CIPA DC-007) directory. Offsets
    /// count from the TIFF header that follows the "MPF\0" tag. Returns null for anything that
    /// doesn't parse cleanly or points outside the bytes read.
    /// </summary>
    internal static (int Start, int Length)? FindSecondaryJpeg(ReadOnlySpan<byte> jpeg)
    {
        if (jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8)
            return null;

        var position = 2;
        while (position + 4 <= jpeg.Length && jpeg[position] == 0xFF)
        {
            var marker = jpeg[position + 1];
            if (marker == 0xDA || marker == 0xD9)
                return null;
            if (marker == 0x01 || marker is >= 0xD0 and <= 0xD7 || marker == 0xFF)
            {
                position += marker == 0xFF ? 1 : 2;
                continue;
            }

            var segmentLength = (jpeg[position + 2] << 8) | jpeg[position + 3];
            if (segmentLength < 2 || position + 2 + segmentLength > jpeg.Length)
                return null;

            if (marker == 0xE2 && segmentLength >= 16 && jpeg.Slice(position + 4, 4).SequenceEqual("MPF\0"u8))
                return ReadSecondaryEntry(jpeg, position + 8, position + 2 + segmentLength);

            position += 2 + segmentLength;
        }

        return null;
    }

    private static (int Start, int Length)? ReadSecondaryEntry(ReadOnlySpan<byte> jpeg, int tiff, int segmentEnd)
    {
        bool little;
        if (jpeg[tiff] == (byte)'I' && jpeg[tiff + 1] == (byte)'I')
            little = true;
        else if (jpeg[tiff] == (byte)'M' && jpeg[tiff + 1] == (byte)'M')
            little = false;
        else
            return null;

        if (tiff + 8 > segmentEnd)
            return null;

        var ifd = tiff + (long)U32(jpeg, tiff + 4, little);
        if (ifd + 2 > segmentEnd)
            return null;

        var count = U16(jpeg, (int)ifd, little);
        for (var i = 0; i < count; i++)
        {
            var entry = (int)ifd + 2 + (12 * i);
            if (entry + 12 > segmentEnd)
                return null;
            if (U16(jpeg, entry, little) != 0xB002)
                continue;

            var entriesLength = U32(jpeg, entry + 4, little);
            var entries = tiff + (long)U32(jpeg, entry + 8, little);
            var pictures = entriesLength / 16;
            if (pictures < 2 || entries + (16L * pictures) > segmentEnd)
                return null;

            for (var picture = 1; picture < pictures; picture++)
            {
                var at = (int)(entries + (16 * picture));
                long size = U32(jpeg, at + 4, little);
                var start = tiff + (long)U32(jpeg, at + 8, little);
                if (size > 4 && start > tiff && start + size <= jpeg.Length &&
                    jpeg[(int)start] == 0xFF && jpeg[(int)start + 1] == 0xD8)
                {
                    return ((int)start, (int)size);
                }
            }

            return null;
        }

        return null;
    }

    private static uint U32(ReadOnlySpan<byte> data, int at, bool little)
        => little ? BinaryPrimitives.ReadUInt32LittleEndian(data[at..]) : BinaryPrimitives.ReadUInt32BigEndian(data[at..]);

    private static int U16(ReadOnlySpan<byte> data, int at, bool little)
        => little ? BinaryPrimitives.ReadUInt16LittleEndian(data[at..]) : BinaryPrimitives.ReadUInt16BigEndian(data[at..]);

    private static bool IsJpeg(string extension)
        => extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase) ||
           extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase) ||
           extension.Equals(".jpe", StringComparison.OrdinalIgnoreCase) ||
           extension.Equals(".jfif", StringComparison.OrdinalIgnoreCase);

    private static bool ContainsMultiPictureFormat(ReadOnlySpan<byte> bytes)
    {
        // JPEG APP2 Multi-Picture Format segments start with the ASCII tag "MPF\0". Ultra HDR
        // stores its gain-map image as the second picture in that directory.
        ReadOnlySpan<byte> marker = [0x4D, 0x50, 0x46, 0x00];
        return bytes.IndexOf(marker) >= 0;
    }

    private static string MatchedValue(Match match)
        => match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value;

    private static string? ReadFirst(string text, Regex pattern)
    {
        var match = pattern.Match(text);
        if (!match.Success) return null;
        var value = MatchedValue(match).Trim();
        return value.Length == 0 ? null : value;
    }

    private static double? ReadExtreme(string text, Regex pattern, bool max)
    {
        double? result = null;
        foreach (Match match in pattern.Matches(text))
        {
            foreach (var token in XmlTagPattern().Replace(MatchedValue(match), " ").Split([' ', ',', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (!double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
                    double.IsNaN(value) || double.IsInfinity(value))
                {
                    continue;
                }

                result = result is null
                    ? value
                    : max ? Math.Max(result.Value, value) : Math.Min(result.Value, value);
            }
        }

        return result;
    }

    private static int ReadFully(Stream stream, byte[] buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = stream.Read(buffer, total, buffer.Length - total);
            if (read == 0) break;
            total += read;
        }

        return total;
    }

    private static readonly Encoding Latin1 = Encoding.Latin1;

    // hdrgm fields appear as either XML attributes (hdrgm:GainMapMax="1.5") or elements
    // (<hdrgm:GainMapMax>1.5</hdrgm:GainMapMax>); both forms are matched. A per-channel minimum or
    // maximum is an rdf:Seq of three values inside the element, as libultrahdr writes it.
    [GeneratedRegex(@"hdrgm:Version\s*=\s*""([^""]*)""|<hdrgm:Version>([^<]*)</hdrgm:Version>", RegexOptions.IgnoreCase)]
    private static partial Regex VersionPattern();

    [GeneratedRegex(@"hdrgm:GainMapMin\s*=\s*""([^""]*)""|<hdrgm:GainMapMin>(.*?)</hdrgm:GainMapMin>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex GainMapMinPattern();

    [GeneratedRegex(@"hdrgm:GainMapMax\s*=\s*""([^""]*)""|<hdrgm:GainMapMax>(.*?)</hdrgm:GainMapMax>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex GainMapMaxPattern();

    [GeneratedRegex(@"<[^>]*>")]
    private static partial Regex XmlTagPattern();

    [GeneratedRegex(@"hdrgm:HDRCapacityMin\s*=\s*""([^""]*)""|<hdrgm:HDRCapacityMin>([^<]*)</hdrgm:HDRCapacityMin>", RegexOptions.IgnoreCase)]
    private static partial Regex HdrCapacityMinPattern();

    [GeneratedRegex(@"hdrgm:HDRCapacityMax\s*=\s*""([^""]*)""|<hdrgm:HDRCapacityMax>([^<]*)</hdrgm:HDRCapacityMax>", RegexOptions.IgnoreCase)]
    private static partial Regex HdrCapacityMaxPattern();
}

public enum GainMapFlavor
{
    None,
    UltraHdr,
    AppleGainMap,
    Iso21496,
    GainMapMetadata,
}

public sealed record GainMapInspection(
    bool Present,
    GainMapFlavor Flavor,
    double? MinBoostStops,
    double? MaxBoostStops,
    double? HdrCapacityMinStops,
    double? HdrCapacityMaxStops,
    string? Version,
    bool HasMultiPictureImage)
{
    public static GainMapInspection Absent { get; } =
        new(false, GainMapFlavor.None, null, null, null, null, null, false);
}
