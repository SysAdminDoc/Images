using System.IO;
using ImageMagick;
using NetVips;
using VipsImage = NetVips.Image;
using Vips = NetVips.NetVips;

namespace Images.Benchmarks;

/// <summary>
/// Which formats the app reads that the NetVips.Native build cannot. Magick.NET writes a small
/// sample of each, and libvips tries to decode it twice: with its untrusted loaders allowed and
/// with them blocked, as an app would run it.
/// </summary>
internal static class Formats
{
    private const int Width = 64;
    private const int Height = 48;

    private static readonly (string Name, string Extension, MagickFormat? Format)[] Samples =
    [
        ("PNG", ".png", MagickFormat.Png),
        ("JPEG", ".jpg", MagickFormat.Jpeg),
        ("TIFF", ".tif", MagickFormat.Tiff),
        ("WebP", ".webp", MagickFormat.WebP),
        ("GIF", ".gif", MagickFormat.Gif),
        ("AVIF", ".avif", MagickFormat.Avif),
        ("HEIC", ".heic", MagickFormat.Heic),
        ("JPEG XL", ".jxl", MagickFormat.Jxl),
        ("JPEG 2000", ".jp2", MagickFormat.Jp2),
        ("OpenEXR", ".exr", MagickFormat.Exr),
        ("Radiance HDR", ".hdr", MagickFormat.Hdr),
        ("PSD", ".psd", MagickFormat.Psd),
        ("BMP", ".bmp", MagickFormat.Bmp),
        ("TGA", ".tga", MagickFormat.Tga),
        ("ICO", ".ico", MagickFormat.Ico),
        ("DDS", ".dds", MagickFormat.Dds),
        ("QOI", ".qoi", MagickFormat.Qoi),
        ("PPM", ".ppm", MagickFormat.Ppm),
        ("PFM", ".pfm", MagickFormat.Pfm),
        ("FITS", ".fits", MagickFormat.Fits),
        ("PDF", ".pdf", MagickFormat.Pdf),
        ("SVG", ".svg", null),
    ];

    public static int Check(string work)
    {
        var folder = Path.Combine(work, "formats");
        if (Directory.Exists(folder))
            Directory.Delete(folder, recursive: true);
        Directory.CreateDirectory(folder);

        // Every decode below must really run, not come back from libvips' operation cache.
        Cache.Max = 0;
        Console.WriteLine("| Format | libvips loader | Decodes | Decodes with untrusted loaders blocked |");
        Console.WriteLine("|---|---|---|---|");
        foreach (var (name, extension, format) in Samples)
        {
            var path = Path.Combine(folder, "sample" + extension);
            var made = Make(path, format);
            if (made is not null)
            {
                Console.WriteLine($"| {name} | (no sample: {made}) | n/a | n/a |");
                continue;
            }

            var (blocked, _) = TryDecode(path, blockUntrusted: true);
            var (allowed, loader) = TryDecode(path, blockUntrusted: false);
            Console.WriteLine($"| {name} | {loader} | {allowed} | {blocked} |");
        }
        return 0;
    }

    private static string? Make(string path, MagickFormat? format)
    {
        if (format is null)
        {
            File.WriteAllText(
                path,
                $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{Width}\" height=\"{Height}\">" +
                "<rect width=\"100%\" height=\"100%\" fill=\"#3060c0\"/></svg>");
            return null;
        }

        try
        {
            using var image = new MagickImage(new MagickColor(48, 96, 192), Width, Height);
            image.Write(path, format.Value);
            return null;
        }
        catch (MagickException ex)
        {
            return FirstLine(ex.Message);
        }
    }

    private static (string Result, string Loader) TryDecode(string path, bool blockUntrusted)
    {
        Vips.BlockUntrusted = blockUntrusted;
        try
        {
            using var image = VipsImage.NewFromFile(path);
            _ = image.Avg();
            var loader = image.Get("vips-loader") as string ?? "?";
            return (image.Width == Width && image.Height == Height ? "yes" : $"yes, {image.Width} x {image.Height}", loader);
        }
        catch (VipsException ex)
        {
            return ("no: " + FirstLine(ex.Message), "none");
        }
    }

    private static string FirstLine(string text)
    {
        var line = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? text;
        return line.Replace('|', '/');
    }
}
