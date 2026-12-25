using System.IO;
using System.Text;
using Images.Services;

namespace Images.Tests;

public sealed class GainMapInspectionServiceTests
{
    [Fact]
    public void Inspect_UltraHdrXmpWithMultiPicture_ReportsUltraHdrAndBoostRange()
    {
        var bytes = Compose(
            MultiPictureMarker(),
            Xmp("""
                hdrgm:Version="1.0"
                hdrgm:GainMapMin="0.0"
                hdrgm:GainMapMax="3.0"
                hdrgm:HDRCapacityMin="0.0"
                hdrgm:HDRCapacityMax="3.0"
                """));

        var result = GainMapInspectionService.Inspect(bytes);

        Assert.True(result.Present);
        Assert.Equal(GainMapFlavor.UltraHdr, result.Flavor);
        Assert.True(result.HasMultiPictureImage);
        Assert.Equal("1.0", result.Version);
        Assert.Equal(0.0, result.MinBoostStops);
        Assert.Equal(3.0, result.MaxBoostStops);
        Assert.Equal(3.0, result.HdrCapacityMaxStops);
    }

    [Fact]
    public void Inspect_HdrgmElementFormWithoutMultiPicture_ReportsGainMapMetadata()
    {
        var bytes = Encoding.Latin1.GetBytes(
            "<x:xmpmeta xmlns:hdrgm=\"http://ns.adobe.com/hdr-gain-map/1.0/\">" +
            "<hdrgm:Version>1.0</hdrgm:Version>" +
            "<hdrgm:GainMapMax>2.5</hdrgm:GainMapMax>" +
            "</x:xmpmeta>");

        var result = GainMapInspectionService.Inspect(bytes);

        Assert.True(result.Present);
        Assert.Equal(GainMapFlavor.GainMapMetadata, result.Flavor);
        Assert.False(result.HasMultiPictureImage);
        Assert.Equal(2.5, result.MaxBoostStops);
    }

    [Fact]
    public void Inspect_PerChannelBoost_TakesMinAndMaxAcrossChannels()
    {
        var bytes = Xmp("""hdrgm:GainMapMin="0.1 0.2 0.0" hdrgm:GainMapMax="2.0,3.5,3.0" """);

        var result = GainMapInspectionService.Inspect(bytes);

        Assert.Equal(0.0, result.MinBoostStops);
        Assert.Equal(3.5, result.MaxBoostStops);

        // libultrahdr writes each channel as an rdf:Seq item inside the element.
        var sequence = GainMapInspectionService.Inspect(Encoding.Latin1.GetBytes("""
            <x:xmpmeta xmlns:hdrgm="http://ns.adobe.com/hdr-gain-map/1.0/">
               <hdrgm:GainMapMin>
                <rdf:Seq>
                 <rdf:li>-0.256907</rdf:li>
                 <rdf:li>-0.280284</rdf:li>
                </rdf:Seq>
               </hdrgm:GainMapMin>
               <hdrgm:GainMapMax><rdf:Seq><rdf:li>1.2</rdf:li><rdf:li>1.277969</rdf:li></rdf:Seq></hdrgm:GainMapMax>
            </x:xmpmeta>
            """));
        Assert.Equal((-0.280284, 1.277969), (sequence.MinBoostStops, sequence.MaxBoostStops));
    }

    [Fact]
    public void Inspect_AppleAuxMarker_ReportsAppleFlavor()
    {
        var bytes = Encoding.Latin1.GetBytes("....urn:com:apple:photo:2020:aux:hdrgainmap....");

        var result = GainMapInspectionService.Inspect(bytes);

        Assert.True(result.Present);
        Assert.Equal(GainMapFlavor.AppleGainMap, result.Flavor);
    }

    [Fact]
    public void Inspect_IsoMarker_ReportsIsoFlavor()
    {
        var bytes = Encoding.Latin1.GetBytes("....urn:iso:std:iso:ts:21496:-1....");

        var result = GainMapInspectionService.Inspect(bytes);

        Assert.True(result.Present);
        Assert.Equal(GainMapFlavor.Iso21496, result.Flavor);
    }

    [Fact]
    public void Inspect_PlainImageWithMultiPictureButNoGainMap_ReportsAbsent()
    {
        // A multi-picture JPEG (e.g. a thumbnail directory) with no gain-map metadata is not a gain map.
        var result = GainMapInspectionService.Inspect(MultiPictureMarker());

        Assert.False(result.Present);
        Assert.Equal(GainMapFlavor.None, result.Flavor);
    }

    [Fact]
    public void Inspect_MissingFile_ReportsAbsent()
    {
        var result = GainMapInspectionService.Inspect(@"C:\__nonexistent__\photo.jpg");
        Assert.False(result.Present);
    }

    private static byte[] MultiPictureMarker() => [0x4D, 0x50, 0x46, 0x00, 0x00, 0x00];

    private static byte[] Xmp(string body)
        => Encoding.Latin1.GetBytes(
            "<x:xmpmeta xmlns:hdrgm=\"http://ns.adobe.com/hdr-gain-map/1.0/\" " + body + "></x:xmpmeta>");

    private static byte[] Compose(params byte[][] parts)
    {
        using var stream = new MemoryStream();
        foreach (var part in parts)
            stream.Write(part);
        return stream.ToArray();
    }

    [Fact]
    public void ExtractGainMap_DecodesTheSecondPictureAndIgnoresAPlainJpeg()
    {
        using var temp = TestDirectory.Create();
        var (bytes, primarySize, gainMapSize) = UltraHdrFixture.Build();
        var hdr = Path.Combine(temp.Path, "ultra.jpg");
        File.WriteAllBytes(hdr, bytes);
        var plain = Path.Combine(temp.Path, "plain.jpg");
        File.WriteAllBytes(plain, UltraHdrFixture.Jpeg(ImageMagick.MagickColors.SteelBlue, 32, 16));

        Assert.True(GainMapInspectionService.CanExtract(GainMapInspectionService.Inspect(hdr), hdr));
        Assert.Equal((primarySize, gainMapSize), GainMapInspectionService.FindSecondaryJpeg(bytes));
        var map = GainMapInspectionService.ExtractGainMap(hdr);
        Assert.NotNull(map);
        Assert.Equal((8, 4), (map.PixelWidth, map.PixelHeight));
        Assert.Equal(System.Windows.Media.PixelFormats.Gray8, map.Format);
        var pixels = new byte[8 * 4];
        map.CopyPixels(pixels, 8, 0);
        Assert.All(pixels, value => Assert.True(value > 200, $"gain map pixel {value} should be near white"));

        Assert.Null(GainMapInspectionService.FindSecondaryJpeg(File.ReadAllBytes(plain)));
        Assert.Null(GainMapInspectionService.ExtractGainMap(plain));
        Assert.False(GainMapInspectionService.CanExtract(GainMapInspectionService.Inspect(plain), plain));
    }
}

/// <summary>
/// Builds an Ultra HDR style JPEG: hdrgm XMP, an APP2 Multi-Picture directory, and a white 8x4
/// gain map appended after a 32x16 primary.
/// </summary>
internal static class UltraHdrFixture
{
    public static byte[] Jpeg(ImageMagick.MagickColor color, uint width, uint height)
    {
        using var image = new ImageMagick.MagickImage(color, width, height) { Format = ImageMagick.MagickFormat.Jpeg };
        return image.ToByteArray();
    }

    public static (byte[] Bytes, int PrimarySize, int GainMapSize) Build()
    {
        var primary = Jpeg(ImageMagick.MagickColors.SteelBlue, 32, 16);
        var gainMap = Jpeg(ImageMagick.MagickColors.White, 8, 4);
        var xmp = Encoding.ASCII.GetBytes(
            "http://ns.adobe.com/xap/1.0/\0" +
            "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">" +
            "<rdf:Description xmlns:hdrgm=\"http://ns.adobe.com/hdr-gain-map/1.0/\" hdrgm:Version=\"1.0\" hdrgm:GainMapMax=\"2.0\"/>" +
            "</rdf:RDF></x:xmpmeta>");

        const int TiffLength = 8 + 2 + (12 * 2) + 4 + 32;
        var app1Total = 4 + xmp.Length;
        var app2Total = 4 + 4 + TiffLength;
        var tiffStart = 2 + app1Total + 8;
        var primarySize = 2 + app1Total + app2Total + (primary.Length - 2);

        var tiff = new List<byte>();
        tiff.AddRange("MM"u8.ToArray());
        tiff.AddRange([0x00, 0x2A]);
        tiff.AddRange(Be32(8));
        tiff.AddRange(Be16(2));
        tiff.AddRange([.. Be16(0xB000), .. Be16(7), .. Be32(4), .. "0100"u8.ToArray()]);
        tiff.AddRange([.. Be16(0xB002), .. Be16(7), .. Be32(32), .. Be32(8 + 2 + 24 + 4)]);
        tiff.AddRange(Be32(0));
        tiff.AddRange([.. Be32(0x00030000), .. Be32((uint)primarySize), .. Be32(0), .. Be16(0), .. Be16(0)]);
        tiff.AddRange([.. Be32(0), .. Be32((uint)gainMap.Length), .. Be32((uint)(primarySize - tiffStart)), .. Be16(0), .. Be16(0)]);

        var file = new List<byte> { 0xFF, 0xD8, 0xFF, 0xE1 };
        file.AddRange(Be16(2 + xmp.Length));
        file.AddRange(xmp);
        file.AddRange([0xFF, 0xE2]);
        file.AddRange(Be16(2 + 4 + tiff.Count));
        file.AddRange("MPF\0"u8.ToArray());
        file.AddRange(tiff);
        file.AddRange(primary.AsSpan(2).ToArray());
        if (file.Count != primarySize)
            throw new InvalidOperationException($"Fixture primary is {file.Count} bytes, expected {primarySize}.");
        file.AddRange(gainMap);
        return (file.ToArray(), primarySize, gainMap.Length);
    }

    private static byte[] Be16(int value) => [(byte)(value >> 8), (byte)value];

    private static byte[] Be32(uint value) => [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];
}
