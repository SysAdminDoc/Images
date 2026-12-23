using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Xml.Linq;
using ImageMagick;

namespace Images.Tests;

/// <summary>
/// Photos of four colored quarters, stored in each of the eight directions a camera can write.
/// Upright they're red and green on top, blue and yellow below.
/// </summary>
internal static class TurnedPhotos
{
    public const uint Width = 96;
    public const uint Height = 64;

    private static readonly byte[] Red = [220, 20, 20];
    private static readonly byte[] Green = [20, 180, 20];
    private static readonly byte[] Blue = [20, 20, 220];
    private static readonly byte[] Yellow = [230, 220, 20];

    public static string Write(string folder, string name, int orientation)
    {
        using var image = CreateStored(orientation);
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.Orientation, (ushort)orientation);
        exif.SetValue(ExifTag.Make, "A camera maker");
        image.SetProfile(exif);
        image.Orientation = (ImageMagick.Orientation)orientation;
        image.SetProfile(new XmpProfile(Encoding.UTF8.GetBytes(
            $"""<x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#"><rdf:Description rdf:about="" xmlns:tiff="http://ns.adobe.com/tiff/1.0/" xmlns:exif="http://ns.adobe.com/exif/1.0/" tiff:Orientation="{orientation}" exif:GPSLatitude="10,0N" exif:GPSLongitude="20,0E"/></rdf:RDF></x:xmpmeta>""")));

        image.Quality = 95;
        image.Settings.SetDefine(MagickFormat.Jpeg, "sampling-factor", "4:4:4");
        var path = Path.Combine(folder, name);
        image.Write(path);
        return path;
    }

    /// <summary>
    /// Where a pixel of the upright picture sits in the file. The EXIF specification defines each
    /// value by the side of the picture that row 0 and column 0 of the file belong to.
    /// </summary>
    public static (int X, int Y) ToStored(int orientation, int x, int y)
    {
        var (right, bottom) = ((int)Width - 1 - x, (int)Height - 1 - y);
        return orientation switch
        {
            1 => (x, y),
            2 => (right, y),
            3 => (right, bottom),
            4 => (x, bottom),
            5 => (y, x),
            6 => (y, right),
            7 => (bottom, right),
            8 => (bottom, x),
            _ => throw new ArgumentOutOfRangeException(nameof(orientation))
        };
    }

    public static void AssertUpright(IMagickImage<float> image)
    {
        Assert.Equal((Width, Height), (image.Width, image.Height));
        using var pixels = image.GetPixels();
        AssertQuarters((x, y) =>
        {
            var color = pixels.GetPixel(x, y).ToColor()!.ToByteArray();
            return (color[0], color[1], color[2]);
        }, (int)Width, (int)Height);
    }

    public static void AssertUpright(ImageSource source)
    {
        var bitmap = new FormatConvertedBitmap(Assert.IsAssignableFrom<BitmapSource>(source), PixelFormats.Bgra32, null, 0);
        Assert.Equal(((int)Width, (int)Height), (bitmap.PixelWidth, bitmap.PixelHeight));
        AssertQuarters((x, y) =>
        {
            var pixel = new byte[4];
            bitmap.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
            return (pixel[2], pixel[1], pixel[0]);
        }, bitmap.PixelWidth, bitmap.PixelHeight);
    }

    /// <summary>Checks the file the way a program does that follows the tag, and one that doesn't.</summary>
    public static void AssertFileIsUpright(string path)
    {
        using var image = new MagickImage(path);
        Assert.True(image.Orientation is ImageMagick.Orientation.Undefined or ImageMagick.Orientation.TopLeft, $"{image.Orientation}");
        Assert.True(image.GetExifProfile()?.GetValue(ExifTag.Orientation)?.Value is null or 1);
        if (image.GetXmpProfile()?.ToXDocument() is { } xmp)
            Assert.DoesNotContain(
                xmp.Descendants().Attributes(),
                attribute => attribute.Name.LocalName == "Orientation" && attribute.Value != "1");
        AssertUpright(image);
    }

    public static void AssertColor((byte R, byte G, byte B) expected, (byte R, byte G, byte B) actual, string where)
        => Assert.True(
            Math.Abs(expected.R - actual.R) <= 30 && Math.Abs(expected.G - actual.G) <= 30 && Math.Abs(expected.B - actual.B) <= 30,
            $"{where}: expected {expected}, found {actual}");

    public static (byte R, byte G, byte B) ColorAt(int x, int y) => ToTuple(At(x, y));

    private static void AssertQuarters(Func<int, int, (byte, byte, byte)> read, int width, int height)
    {
        foreach (var (x, y) in new[] { (0.25, 0.25), (0.75, 0.25), (0.25, 0.75), (0.75, 0.75) })
            AssertColor(
                ColorAt((int)(x * Width), (int)(y * Height)),
                read((int)(x * width), (int)(y * height)),
                $"{x:P0} across, {y:P0} down");
    }

    private static MagickImage CreateStored(int orientation)
    {
        var sideways = orientation >= 5;
        var (width, height) = sideways ? (Height, Width) : (Width, Height);
        var bytes = new byte[width * height * 3];
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var (storedX, storedY) = ToStored(orientation, x, y);
                At(x, y).CopyTo(bytes, (int)((storedY * width) + storedX) * 3);
            }
        }

        return new MagickImage(bytes, new PixelReadSettings(width, height, StorageType.Char, PixelMapping.RGB));
    }

    private static byte[] At(int x, int y)
        => y < Height / 2
            ? x < Width / 2 ? Red : Green
            : x < Width / 2 ? Blue : Yellow;

    private static (byte, byte, byte) ToTuple(byte[] color) => (color[0], color[1], color[2]);
}
