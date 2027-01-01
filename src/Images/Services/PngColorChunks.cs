using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using Images.Localization;

namespace Images.Services;

/// <summary>
/// The four bytes of a PNG <c>cICP</c> chunk: colour primaries, transfer function, matrix and range,
/// coded as ITU-T H.273 codes them. The third edition of PNG labels HDR and wide-gamut pictures this
/// way, and the label outranks an ICC profile.
/// </summary>
public sealed record PngCicp(byte Primaries, byte Transfer, byte Matrix, bool FullRange)
{
    public const byte TransferPq = 16;
    public const byte TransferHlg = 18;

    public bool IsPq => Transfer == TransferPq;
    public bool IsHlg => Transfer == TransferHlg;
    public bool IsHdr => IsPq || IsHlg;

    /// <summary>The primaries and white as x,y pairs, or null for a code the viewer doesn't draw.</summary>
    public IReadOnlyList<float>? Chromaticities => Primaries switch
    {
        1 => SceneChromaticities.Rec709,
        9 => SceneChromaticities.Rec2020,
        12 => SceneChromaticities.DisplayP3,
        _ => null,
    };

    /// <summary>The BT.709, BT.601, sRGB and BT.2020 SDR curves, all drawn with the sRGB curve.</summary>
    public bool HasSdrCurve => Transfer is 1 or 6 or 13 or 14 or 15;

    public string PrimariesName => Primaries switch
    {
        1 => "BT.709",
        4 => "BT.470 M",
        5 => Strings.Format(nameof(Strings.PngBt601LinesFormat), "625"),
        6 => Strings.Format(nameof(Strings.PngBt601LinesFormat), "525"),
        9 => "BT.2020",
        10 => "CIE XYZ",
        11 => "DCI-P3",
        12 => "Display P3",
        22 => "EBU 3213",
        _ => Strings.Format("ColorAnalysisCicpCodeFormat", Primaries),
    };

    public string TransferName => Transfer switch
    {
        1 => "BT.709",
        4 => Strings.Format(nameof(Strings.PngGammaFormat), "2.2"),
        5 => Strings.Format(nameof(Strings.PngGammaFormat), "2.8"),
        6 => "BT.601",
        8 => Strings.Get("ColorAnalysisCicpLinear"),
        13 => "sRGB",
        14 or 15 => "BT.2020",
        TransferPq => "PQ",
        TransferHlg => "HLG",
        _ => Strings.Format("ColorAnalysisCicpCodeFormat", Transfer),
    };
}

/// <summary>A PNG <c>mDCV</c> chunk: the primaries, white and light range of the display the picture was graded on.</summary>
public sealed record PngMasteringDisplay(IReadOnlyList<float> Chromaticities, double MaxNits, double MinNits);

/// <summary>A PNG <c>cLLI</c> chunk: the brightest pixel and the brightest frame average, in nits.</summary>
public sealed record PngLightLevels(double MaxCll, double MaxFall);

/// <summary>
/// The colour labels a PNG carries ahead of its pixels that Windows' PNG decoder and ImageMagick's
/// both read past: <c>cICP</c>, <c>mDCV</c> and <c>cLLI</c>, and whether an ICC profile sits beside them.
/// </summary>
public sealed record PngColorChunks(PngCicp? Cicp, PngMasteringDisplay? Mastering, PngLightLevels? LightLevels, bool HasIccProfile)
{
    private const int MaxChunks = 4096;
    private static ReadOnlySpan<byte> Signature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    private static readonly ConcurrentDictionary<byte, byte[]> Profiles = new();

    public bool IsHdr => Cicp is { IsHdr: true };

    /// <summary>The labels in a whole PNG or its first part, or null when it's not a PNG or has none of them.</summary>
    public static PngColorChunks? Read(ReadOnlySpan<byte> png)
    {
        if (png.Length < 8 || !png[..8].SequenceEqual(Signature))
            return null;

        var labels = new Builder();
        var at = 8;
        for (var count = 0; count < MaxChunks && at + 8 <= png.Length; count++)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(png[at..]);
            var type = png.Slice(at + 4, 4);
            if (type.SequenceEqual("IDAT"u8) || type.SequenceEqual("IEND"u8) || length > (uint)(png.Length - at - 12))
                break;
            labels.Take(type, png.Slice(at + 8, (int)length));
            at += 12 + (int)length;
        }
        return labels.Build();
    }

    /// <summary>Reads the labels from a PNG file, skipping over every chunk it doesn't need.</summary>
    public static PngColorChunks? ReadFile(string path)
    {
        try
        {
            using var stream = MagickSafeReader.OpenSharedRead(path);
            Span<byte> head = stackalloc byte[8];
            if (stream.ReadAtLeast(head, 8, throwOnEndOfStream: false) < 8 || !head.SequenceEqual(Signature))
                return null;

            var labels = new Builder();
            for (var count = 0; count < MaxChunks; count++)
            {
                if (stream.ReadAtLeast(head, 8, throwOnEndOfStream: false) < 8)
                    break;
                var length = BinaryPrimitives.ReadUInt32BigEndian(head);
                var type = head[4..8];
                if (type.SequenceEqual("IDAT"u8) || type.SequenceEqual("IEND"u8) || length > stream.Length - stream.Position - 4)
                    break;
                if (Builder.Wants(type) is { } wanted && length <= wanted)
                {
                    var data = new byte[length];
                    stream.ReadExactly(data);
                    labels.Take(type, data);
                    stream.Seek(4, SeekOrigin.Current);
                }
                else
                {
                    labels.Take(type, []);
                    stream.Seek(length + 4L, SeekOrigin.Current);
                }
            }
            return labels.Build();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>The labels of a file the viewer opens as a PNG, or null for any other kind of file.</summary>
    public static PngColorChunks? ForFile(string path)
        => Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase) ? ReadFile(path) : null;

    /// <summary>
    /// The PNG with an ICC profile in place of an SDR <c>cICP</c> label, so Windows and ImageMagick
    /// draw a Display P3 or BT.2020 picture the way they draw one tagged with that profile. The
    /// <c>sRGB</c>, <c>gAMA</c> and <c>cHRM</c> chunks, which the label outranks, go too. The same
    /// array comes back when there's nothing to change: no label, an HDR one, or plain sRGB.
    /// </summary>
    public static byte[] WithIccProfileForCicp(byte[] png)
    {
        if (Read(png) is not { Cicp: { } cicp } labels ||
            cicp.IsHdr || cicp.Matrix != 0 || !cicp.HasSdrCurve ||
            cicp.Chromaticities is not { } primaries ||
            (!labels.HasIccProfile && SceneChromaticities.Same(primaries, SceneChromaticities.Rec709)))
            return png;

        var profile = Profiles.GetOrAdd(cicp.Primaries, _ => cicp.Primaries == 12
            ? IccMatrixProfile.DisplayP3
            : IccMatrixProfile.CreateWithSrgbCurve($"{cicp.PrimariesName} (cICP)", primaries));
        using var output = new MemoryStream(png.Length + profile.Length);
        output.Write(png, 0, 8);
        var at = 8;
        while (at + 12 <= png.Length)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(at));
            var type = png.AsSpan(at + 4, 4);
            var whole = 12L + length;
            if (whole > png.Length - at)
                break;
            if (type.SequenceEqual("cICP"u8))
                WriteChunk(output, "iCCP"u8, IccpData(cicp.PrimariesName, profile));
            else if (!type.SequenceEqual("iCCP"u8) && !type.SequenceEqual("sRGB"u8) && !type.SequenceEqual("gAMA"u8) && !type.SequenceEqual("cHRM"u8))
                output.Write(png, at, (int)whole);
            at += (int)whole;
            if (type.SequenceEqual("IDAT"u8))
                break;
        }
        output.Write(png, at, png.Length - at);
        return output.ToArray();
    }

    /// <summary>The label as the Details pane says it, such as "BT.2020 primaries, PQ transfer (HDR)".</summary>
    public string? Describe()
        => Cicp is not { } cicp ? null
            : Strings.Format(cicp.IsHdr ? "ColorAnalysisCicpHdrFormat" : "ColorAnalysisCicpFormat", cicp.PrimariesName, cicp.TransferName);

    public string? DescribeMastering()
        => Mastering is not { } display ? null
            : Strings.Format("ColorAnalysisMasteringDisplayFormat", Nits(display.MinNits), Nits(display.MaxNits));

    public string? DescribeLightLevels()
        => LightLevels is not { } levels ? null
            : Strings.Format("ColorAnalysisLightLevelsFormat", Nits(levels.MaxCll), Nits(levels.MaxFall));

    private static string Nits(double value)
        => value.ToString(value < 10 ? "0.####" : "N0", CultureInfo.CurrentCulture);

    private static byte[] IccpData(string name, byte[] profile)
    {
        using var data = new MemoryStream();
        foreach (var c in $"{name} (cICP)")
            data.WriteByte(c is >= ' ' and <= '~' ? (byte)c : (byte)'?');
        data.WriteByte(0);
        data.WriteByte(0);
        using (var zlib = new ZLibStream(data, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(profile);
        return data.ToArray();
    }

    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> number = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(number, (uint)data.Length);
        stream.Write(number);
        var content = new byte[4 + data.Length];
        type.CopyTo(content);
        data.CopyTo(content.AsSpan(4));
        stream.Write(content);
        BinaryPrimitives.WriteUInt32BigEndian(number, Crc32Checksum.Compute(content));
        stream.Write(number);
    }

    private sealed class Builder
    {
        private PngCicp? _cicp;
        private PngMasteringDisplay? _mastering;
        private PngLightLevels? _lightLevels;
        private bool _icc;

        /// <summary>The largest body worth reading for a chunk type, or null for a chunk only noted or skipped.</summary>
        public static uint? Wants(ReadOnlySpan<byte> type)
            => type.SequenceEqual("cICP"u8) ? 4
                : type.SequenceEqual("mDCV"u8) || type.SequenceEqual("mDCv"u8) ? 24
                : type.SequenceEqual("cLLI"u8) || type.SequenceEqual("cLLi"u8) ? 8
                : null;

        public void Take(ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
        {
            // The draft spellings mDCv and cLLi are still found in files written before the third edition.
            if (type.SequenceEqual("cICP"u8) && data.Length == 4)
                _cicp ??= new PngCicp(data[0], data[1], data[2], data[3] != 0);
            else if ((type.SequenceEqual("mDCV"u8) || type.SequenceEqual("mDCv"u8)) && data.Length == 24)
            {
                var chromaticities = new float[8];
                for (var i = 0; i < 8; i++)
                    chromaticities[i] = BinaryPrimitives.ReadUInt16BigEndian(data[(i * 2)..]) * 0.00002f;
                _mastering ??= new PngMasteringDisplay(
                    chromaticities,
                    BinaryPrimitives.ReadUInt32BigEndian(data[16..]) / 10000.0,
                    BinaryPrimitives.ReadUInt32BigEndian(data[20..]) / 10000.0);
            }
            else if ((type.SequenceEqual("cLLI"u8) || type.SequenceEqual("cLLi"u8)) && data.Length == 8)
                _lightLevels ??= new PngLightLevels(
                    BinaryPrimitives.ReadUInt32BigEndian(data) / 10000.0,
                    BinaryPrimitives.ReadUInt32BigEndian(data[4..]) / 10000.0);
            else if (type.SequenceEqual("iCCP"u8))
                _icc = true;
        }

        public PngColorChunks? Build()
            => _cicp is null && _mastering is null && _lightLevels is null
                ? null
                : new PngColorChunks(_cicp, _mastering, _lightLevels, _icc);
    }
}
