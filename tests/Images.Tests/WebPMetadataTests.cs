using System.Buffers.Binary;
using System.Text;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class WebPMetadataTests
{
    [Theory]
    [InlineData(false, false, false, "VP8 ")]
    [InlineData(true, true, false, "VP8L")]
    [InlineData(false, false, true, "VP8X")]
    public void Add_GivesAnyKindOfWebPTheExifAndXmpMagickWouldWrite_AndLeavesThePictureAlone(
        bool lossless, bool alpha, bool colourProfile, string firstBlock)
    {
        using var plain = Picture(lossless, alpha, colourProfile);
        var bare = plain.ToByteArray(MagickFormat.WebP);
        Assert.Equal(firstBlock, Encoding.ASCII.GetString(bare, 12, 4));
        using var tagged = Picture(lossless, alpha, colourProfile);
        AddMetadata(tagged);
        var reference = tagged.ToByteArray(MagickFormat.WebP);

        var result = WebPMetadata.Add(bare, tagged.GetProfile("exif")!.ToByteArray(), tagged.GetProfile("xmp")!.ToByteArray());

        Assert.Equal(Block(reference, "EXIF"), Block(result, "EXIF"));
        Assert.Equal(Block(reference, "XMP "), Block(result, "XMP "));
        Assert.Equal((uint)(result.Length - 8), BinaryPrimitives.ReadUInt32LittleEndian(result.AsSpan(4)));
        using var before = new MagickImage(bare);
        using var written = new MagickImage(result);
        Assert.Equal("Images test camera", written.GetExifProfile()?.GetValue(ExifTag.Make)?.Value);
        Assert.Equal(before.GetColorProfile()?.ToByteArray(), written.GetColorProfile()?.ToByteArray());
        Assert.Equal(alpha, written.HasAlpha);
        Assert.Equal(before.ToByteArray(MagickFormat.Rgba), written.ToByteArray(MagickFormat.Rgba));
    }

    internal static void AddMetadata(MagickImage image)
    {
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.Make, "Images test camera");
        exif.SetValue(ExifTag.Orientation, (ushort)6);
        image.SetProfile(exif);
        // An odd length, so the block needs its padding byte.
        var xmp = "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\"/></x:xmpmeta>";
        image.SetProfile(new XmpProfile(Encoding.UTF8.GetBytes(xmp.Length % 2 == 0 ? xmp + "\n" : xmp)));
    }

    private static MagickImage Picture(bool lossless, bool alpha, bool colourProfile)
    {
        const int width = 21;
        const int height = 13;
        var pixels = new byte[width * height * 4];
        for (var index = 0; index < pixels.Length; index += 4)
        {
            pixels[index] = (byte)(index / 4 % width * 12);
            pixels[index + 1] = 0x90;
            pixels[index + 2] = 0x40;
            pixels[index + 3] = alpha && index == 40 ? (byte)0 : (byte)255;
        }

        var image = new MagickImage(pixels, new PixelReadSettings(width, height, StorageType.Char, PixelMapping.RGBA));
        if (!alpha)
            image.HasAlpha = false;
        if (colourProfile)
            image.SetProfile(ColorProfiles.SRGB);
        image.Quality = 80;
        image.Settings.SetDefine(MagickFormat.WebP, "lossless", lossless ? "true" : "false");
        return image;
    }

    private static byte[] Block(byte[] webp, string name)
    {
        var position = 12;
        while (position + 8 <= webp.Length)
        {
            var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(webp.AsSpan(position + 4));
            if (Encoding.ASCII.GetString(webp, position, 4) == name)
                return webp.AsSpan(position + 8, length).ToArray();
            position += 8 + length + (length & 1);
        }

        Assert.Fail($"The WebP file has no {name} block.");
        return [];
    }
}
