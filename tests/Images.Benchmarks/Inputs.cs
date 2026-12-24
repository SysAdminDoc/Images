using System.IO;
using NetVips;
using VipsImage = NetVips.Image;
using Vips = NetVips.NetVips;

namespace Images.Benchmarks;

/// <summary>
/// Writes the benchmark's inputs: photo-sized JPEGs for the thumbnail and batch jobs, and one
/// large stripped Deflate TIFF for the resize and pyramid jobs. libvips writes them a strip at a
/// time, so even the full 30,000 px TIFF needs little memory to make.
/// </summary>
internal static class Inputs
{
    private const int PhotoWidth = 3000;
    private const int PhotoHeight = 2000;

    public static string BigTiff(string input) => Path.Combine(input, "big.tif");

    public static IReadOnlyList<string> Photos(string input) => Sorted(Path.Combine(input, "photos"));

    public static IReadOnlyList<string> BatchFiles(string input) => Sorted(Path.Combine(input, "batch"));

    public static int Prepare(string input, int thumbFiles, int batchFiles, int tiffEdge)
    {
        if (thumbFiles < 1 || batchFiles < 1 || tiffEdge < 256)
            throw new ArgumentException("Ask for at least one thumbnail, one batch file and a 256 px TIFF.");

        Vips.BlockUntrusted = true;
        var photoDir = Path.Combine(input, "photos");
        var batchDir = Path.Combine(input, "batch");
        Directory.CreateDirectory(photoDir);
        Directory.CreateDirectory(batchDir);

        for (var i = 0; i < thumbFiles; i++)
        {
            var path = Path.Combine(photoDir, $"photo-{i:D5}.jpg");
            if (File.Exists(path)) continue;
            using var photo = Synthetic(PhotoWidth, PhotoHeight, i);
            photo.Jpegsave(path, q: 90);
        }
        TrimTo(photoDir, thumbFiles);

        // The batch set reuses the photos under new names; the copies cost disk, not generation time.
        var photos = Photos(input);
        for (var i = 0; i < batchFiles; i++)
        {
            var path = Path.Combine(batchDir, $"batch-{i:D5}.jpg");
            if (!File.Exists(path))
                File.Copy(photos[i % photos.Count], path);
        }
        TrimTo(batchDir, batchFiles);

        var tiff = BigTiff(input);
        if (File.Exists(tiff))
        {
            using var existing = VipsImage.NewFromFile(tiff);
            if (existing.Width != tiffEdge || existing.Height != tiffEdge)
            {
                existing.Dispose();
                File.Delete(tiff);
            }
        }
        if (!File.Exists(tiff))
        {
            using var big = Synthetic(tiffEdge, tiffEdge, seed: 7);
            big.Tiffsave(tiff, compression: Enums.ForeignTiffCompression.Deflate);
        }

        Console.WriteLine(
            $"{Photos(input).Count} photos ({Megabytes(photoDir)} MB), {BatchFiles(input).Count} batch files " +
            $"({Megabytes(batchDir)} MB), {tiffEdge} x {tiffEdge} TIFF ({new FileInfo(tiff).Length / (1024 * 1024)} MB)");
        return 0;
    }

    // Smooth gradients, a slow wave and a little grain: closer to a photo than flat colour or noise.
    private static VipsImage Synthetic(int width, int height, int seed)
    {
        using var xyz = VipsImage.Xyz(width, height);
        using var x = xyz[0];
        using var y = xyz[1];
        using var red = x * (255.0 / width);
        using var green = y * (255.0 / height);
        using var phase = (x + y * 0.5 + seed * 37.0) * 0.7;
        using var wave = phase.Sin();
        using var blue = wave * 100.0 + 128.0;
        using var rgb = red.Bandjoin(green, blue);
        using var grain = VipsImage.Gaussnoise(width, height, sigma: 6, mean: 0, seed: seed);
        using var grainy = rgb + grain;
        using var bytes = grainy.Cast(Enums.BandFormat.Uchar);
        return bytes.Copy(interpretation: Enums.Interpretation.Srgb);
    }

    private static IReadOnlyList<string> Sorted(string folder)
        => Directory.Exists(folder)
            ? Directory.GetFiles(folder, "*.jpg").Order(StringComparer.Ordinal).ToArray()
            : throw new DirectoryNotFoundException($"Run 'prepare' first: {folder} is missing.");

    private static void TrimTo(string folder, int count)
    {
        foreach (var extra in Directory.GetFiles(folder, "*.jpg").Order(StringComparer.Ordinal).Skip(count))
            File.Delete(extra);
    }

    private static long Megabytes(string folder)
        => Directory.GetFiles(folder).Sum(file => new FileInfo(file).Length) / (1024 * 1024);
}
