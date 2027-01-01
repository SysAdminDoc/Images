using System.Buffers.Binary;
using System.IO;
using System.Text;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

/// <summary>V140-295: a CR3's preview is picked by each JPEG's own header, not by LibRaw's sizes.</summary>
public sealed class RawEmbeddedPreviewTests
{
    [Fact]
    public void ACr3_GivesTheViewerItsLargestJpeg_AndAThumbnailTheSmallestThatCoversIt()
    {
        // The EOS M50 sample carries a 160x120 THMB, a 1620x1080 PRVW and a 6000x4000 JPEG as its
        // first track, which LibRaw reports as 0x0.
        var raw = RawSamples.PathOrSkip("canon24");

        // The 6000x4000 JPEG read at 6/8, the smallest libjpeg scale that still reaches the viewer's
        // 3840; the 1620-pixel PRVW can't.
        using (var viewer = RawEmbeddedPreview.TryRead(raw, ViewDecoder.RawPreviewViewerEdge, orSmaller: true))
            Assert.Equal(4500u, Math.Max(viewer!.Width, viewer.Height));

        using var stream = File.OpenRead(raw);
        Assert.Equal((6000u, 4000u), HeaderSize(RawEmbeddedPreview.ReadCr3Jpeg(stream, ViewDecoder.RawPreviewViewerEdge)));
        Assert.Equal((1620u, 1080u), HeaderSize(RawEmbeddedPreview.ReadCr3Jpeg(stream, 256)));
    }

    [Fact]
    public void ACr3Container_IsWalkedToEveryJpeg_AndMeasuredFromItsFrameHeader()
    {
        var thumb = Jpeg(16, 12);
        var preview = Jpeg(64, 48);
        var full = Jpeg(200, 150);
        var cr3 = BuildCr3(thumb, preview, full);

        using var stream = new MemoryStream(cr3, writable: false);

        Assert.Equal((200u, 150u), HeaderSize(RawEmbeddedPreview.ReadCr3Jpeg(stream, 3840)));
        Assert.Equal((64u, 48u), HeaderSize(RawEmbeddedPreview.ReadCr3Jpeg(stream, 50)));
        Assert.Equal((16u, 12u), HeaderSize(RawEmbeddedPreview.ReadCr3Jpeg(stream, 10)));
        Assert.Null(RawEmbeddedPreview.ReadCr3Jpeg(new MemoryStream(Box("ftyp", [.. "crx "u8])), 256));
    }

    [Fact]
    public void ACr3LibRawCantOpen_StillGivesTheCamerasPreview()
    {
        // LibRaw turns this file down ("not RAW file"), as it does a CR3 from a camera newer than it.
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "new-camera.cr3");
        File.WriteAllBytes(path, BuildCr3(Jpeg(16, 12), Jpeg(64, 48), Jpeg(200, 150)));
        Assert.ThrowsAny<MagickException>(() => MagickSafeReader.Ping(path));

        using var viewer = RawEmbeddedPreview.TryRead(path, ViewDecoder.RawPreviewViewerEdge, orSmaller: true);

        Assert.NotNull(viewer);
        Assert.Equal((200u, 150u), (viewer.Width, viewer.Height));
    }

    private static (uint Width, uint Height) HeaderSize(byte[]? jpeg)
    {
        Assert.NotNull(jpeg);
        using var image = MagickSafeReader.Ping(new MemoryStream(jpeg), ".jpg");
        return (image.Width, image.Height);
    }

    // Built from raw pixels, so no coder the security policy blocks is involved.
    internal static byte[] Jpeg(int width, int height)
    {
        var pixels = new byte[width * height * 3];
        for (var i = 0; i < pixels.Length; i++)
            pixels[i] = (byte)(i * 31 % 251);
        using var image = new MagickImage(pixels, new PixelReadSettings((uint)width, (uint)height, StorageType.Char, PixelMapping.RGB));
        return image.ToByteArray(MagickFormat.Jpeg);
    }

    // The shape of a CR3: THMB in the Canon box inside moov, PRVW in its own box after moov, and a
    // track whose first sample is a JPEG in mdat.
    internal static byte[] BuildCr3(byte[] thumb, byte[] preview, byte[] full)
    {
        byte[] canonUuid = [0x85, 0xC0, 0xB6, 0x87, 0x82, 0x0F, 0x11, 0xE0, 0x81, 0x11, 0xF4, 0xCE, 0x46, 0x2B, 0x6A, 0x48];
        byte[] previewUuid = [0xEA, 0xF4, 0x2B, 0x5E, 0x1C, 0x98, 0x4B, 0x88, 0xB9, 0xFB, 0xB7, 0xDC, 0x40, 0x6E, 0x4D, 0x16];
        var ftyp = Box("ftyp", [.. "crx "u8, 0, 0, 0, 1, .. "crx isom"u8]);
        var thmb = Box("THMB", [.. new byte[16], .. thumb]);
        var prvw = Box("PRVW", [.. new byte[16], .. preview]);
        var previewBox = Box("uuid", [.. previewUuid, .. new byte[8], .. prvw]);

        byte[] Moov(long fullOffset)
        {
            var stsz = Box("stsz", [.. new byte[4], .. Big32((uint)full.Length), .. Big32(1)]);
            var co64 = Box("co64", [.. new byte[4], .. Big32(1), .. Big64(fullOffset)]);
            var trak = Box("trak", Box("mdia", Box("minf", Box("stbl", [.. stsz, .. co64]))));
            return Box("moov", [.. Box("uuid", [.. canonUuid, .. thmb]), .. trak]);
        }

        var mdatStart = ftyp.Length + Moov(0).Length + previewBox.Length;
        return [.. ftyp, .. Moov(mdatStart + 8), .. previewBox, .. Box("mdat", full)];
    }

    private static byte[] Box(string type, byte[] body) => [.. Big32((uint)(body.Length + 8)), .. Encoding.ASCII.GetBytes(type), .. body];

    private static byte[] Big32(uint value)
    {
        var bytes = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(bytes, value);
        return bytes;
    }

    private static byte[] Big64(long value)
    {
        var bytes = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(bytes, value);
        return bytes;
    }
}
