using System.IO;
using ImageMagick;
using Images.Services;
using NetVips;
using VipsImage = NetVips.Image;
using Vips = NetVips.NetVips;

namespace Images.Benchmarks;

/// <summary>
/// Compares what the two engines write for the same job. Each output is decoded and scored with
/// SSIM against a reference made from the source with no lossy step. For a resize that is the
/// source shrunk to the output's size twice over, once by Magick.NET's Lanczos filter and once by
/// libvips' Lanczos3 kernel, so neither engine is scored only against its own resampler. For a
/// full-size tile it is the same pixels cut straight from the source. The two engines' outputs are
/// also scored against each other.
/// </summary>
internal static class Quality
{
    private static readonly BatchProcessorPreset WebCopy = BatchProcessorPreset.Defaults[0];
    private const int ThumbQuality = 80;

    public static int Run(string input, string work, int samples)
    {
        if (samples < 1)
            throw new ArgumentException("Ask for at least one sample.");

        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("IMAGES_DATA_ROOT")))
            Environment.SetEnvironmentVariable("IMAGES_DATA_ROOT", Path.Combine(work, ".data"));
        if (Directory.Exists(work))
            Directory.Delete(work, recursive: true);
        Directory.CreateDirectory(work);
        CodecRuntime.Configure();
        Vips.BlockUntrusted = true;

        using (var same = new MagickImage(MagickColors.Gray, 64, 64))
        {
            // ImageMagick has reported this metric both ways round across releases; identical pictures settle it.
            _similarityIsOne = same.Compare(same, ErrorMetric.StructuralSimilarity) > 0.5;
        }

        var rows = new List<Row>
        {
            Thumbnails(Spread(Inputs.Photos(input), samples), Path.Combine(work, "thumbs")),
            Resizes("resize", [Inputs.BigTiff(input)], Path.Combine(work, "resize")),
            Resizes("batch", Spread(Inputs.BatchFiles(input), samples), Path.Combine(work, "batch")),
            Tiles(Inputs.BigTiff(input), Path.Combine(work, "pyramid")),
        };

        Console.WriteLine($"engines: {MagickNET.Version}; libvips {Vips.Version(0)}.{Vips.Version(1)}.{Vips.Version(2)}");
        Console.WriteLine();
        Console.WriteLine("| Workload | Samples | Output | SSIM against the Magick.NET Lanczos reference, mean (lowest) | SSIM against the libvips Lanczos3 reference, mean (lowest) | Mean size |");
        Console.WriteLine("|---|---:|---|---:|---:|---:|");
        foreach (var row in rows)
        {
            Console.WriteLine($"| {row.Workload} | {row.Samples} | Magick.NET | {Pair(row.MagickOnMagick)} | {Pair(row.MagickOnVips)} | {Kb(row.MagickBytes)} |");
            Console.WriteLine($"| | | NetVips | {Pair(row.VipsOnMagick)} | {Pair(row.VipsOnVips)} | {Kb(row.VipsBytes)} |");
        }

        Console.WriteLine();
        foreach (var row in rows)
        {
            Console.WriteLine(row.BetweenEngines.Count == 0
                ? $"{row.Workload}: the two outputs differ in size, so they were not scored against each other."
                : $"{row.Workload}: Magick.NET output against NetVips output, SSIM {Pair(row.BetweenEngines)} over {row.BetweenEngines.Count} pictures.");
        }

        return 0;
    }

    private static bool _similarityIsOne = true;

    private sealed class Row(string workload)
    {
        public string Workload { get; } = workload;
        public int Samples { get; set; }
        public List<double> MagickOnMagick { get; } = [];
        public List<double> MagickOnVips { get; } = [];
        public List<double> VipsOnMagick { get; } = [];
        public List<double> VipsOnVips { get; } = [];
        public List<double> BetweenEngines { get; } = [];
        public List<long> MagickBytes { get; } = [];
        public List<long> VipsBytes { get; } = [];
    }

    private static Row Thumbnails(IReadOnlyList<string> files, string output)
    {
        var row = new Row("thumbs (256 px WebP, quality 80)");
        var cache = new ThumbnailCache(Path.Combine(output, "magick"), ThumbnailCache.DefaultThumbSize, ThumbnailCache.DefaultDiskCapBytes);
        Directory.CreateDirectory(Path.Combine(output, "vips"));
        foreach (var file in files)
        {
            var byMagick = cache.GenerateAndCache(file) ?? throw new InvalidOperationException($"No thumbnail for {file}.");
            var byVips = Path.Combine(output, "vips", Path.GetFileNameWithoutExtension(file) + ".webp");
            using (var thumb = VipsImage.Thumbnail(file, ThumbnailCache.DefaultThumbSize, height: ThumbnailCache.DefaultThumbSize, size: Enums.Size.Down))
                thumb.Webpsave(byVips, q: ThumbQuality, keep: Enums.ForeignKeep.None);
            ScoreResize(row, file, byMagick, byVips);
        }

        return row;
    }

    private static Row Resizes(string workload, IReadOnlyList<string> files, string output)
    {
        var row = new Row($"{workload} ({WebCopy.MaxWidth} px JPEG, quality {WebCopy.Quality})");
        var index = 0;
        foreach (var file in files)
        {
            var folder = Path.Combine(output, (index++).ToString(System.Globalization.CultureInfo.InvariantCulture));
            var magickFolder = Path.Combine(folder, "magick");
            Directory.CreateDirectory(magickFolder);
            var result = new BatchProcessorService()
                .RunAsync([file], WebCopy, magickFolder, dryRun: false, maxConcurrency: 1)
                .GetAwaiter()
                .GetResult();
            if (result.FailedCount > 0)
                throw new InvalidOperationException($"Magick.NET could not write {file}: {result.Items.First(item => !item.Success).Error}");

            var byMagick = Directory.GetFiles(magickFolder, "*.jpg").Single();
            var byVips = Path.Combine(folder, "vips.jpg");
            using (var image = VipsImage.Thumbnail(file, WebCopy.MaxWidth, height: WebCopy.MaxHeight, size: Enums.Size.Down))
                image.Jpegsave(byVips, q: WebCopy.Quality);
            ScoreResize(row, file, byMagick, byVips);
        }

        return row;
    }

    private static Row Tiles(string tiff, string output)
    {
        var row = new Row("pyramid (full-size 256 px WebP tiles, quality 80)");
        var pyramid = TileService.BuildPyramid(tiff, cacheRoot: Path.Combine(output, "magick"));
        Directory.CreateDirectory(Path.Combine(output, "vips"));
        using (var image = VipsImage.NewFromFile(tiff, access: Enums.Access.Sequential))
        {
            image.Dzsave(
                Path.Combine(output, "vips", "pyramid"),
                tileSize: TileService.DefaultTileSize,
                overlap: TileService.DefaultOverlap,
                suffix: $".webp[Q={ThumbQuality}]",
                keep: Enums.ForeignKeep.None);
        }

        var vipsLevel = Directory.GetDirectories(Path.Combine(output, "vips", "pyramid_files"))
            .OrderByDescending(folder => int.Parse(Path.GetFileName(folder), System.Globalization.CultureInfo.InvariantCulture))
            .First();
        using var source = new MagickImage(tiff);
        var columns = (pyramid.SourceWidth + TileService.DefaultTileSize - 1) / TileService.DefaultTileSize;
        var rows = (pyramid.SourceHeight + TileService.DefaultTileSize - 1) / TileService.DefaultTileSize;
        foreach (var (column, tileRow) in new[] { (0, 0), (columns / 2, rows / 2), (columns - 1, rows - 1), (columns / 3, rows - 1), (columns - 1, rows / 4) }.Distinct())
        {
            var key = new TileKey(pyramid.MaxLevel, column, tileRow);
            var bounds = TileService.GetTileBounds(pyramid, key);
            var byMagick = TileService.GetTilePath(pyramid, key) ?? throw new InvalidOperationException($"Magick.NET wrote no tile {column},{tileRow}.");
            var byVips = Path.Combine(vipsLevel, $"{column}_{tileRow}.webp");

            using var magick = new MagickImage(byMagick);
            using var vips = new MagickImage(byVips);
            // Both lay tiles out the Deep Zoom way: a 256 px step with 1 px of overlap on every inner edge.
            using var reference = source.Clone();
            reference.Crop(new MagickGeometry(bounds.X, bounds.Y, (uint)bounds.Width, (uint)bounds.Height));
            reference.ResetPage();
            if (magick.Width != reference.Width || magick.Height != reference.Height || vips.Width != reference.Width || vips.Height != reference.Height)
            {
                throw new InvalidOperationException(
                    $"Tile {column},{tileRow}: source {reference.Width}x{reference.Height}, Magick.NET {magick.Width}x{magick.Height}, NetVips {vips.Width}x{vips.Height}.");
            }

            var onSourceMagick = Ssim(magick, reference);
            var onSourceVips = Ssim(vips, reference);
            // A tile has one reference, the source itself, so both columns carry it.
            row.MagickOnMagick.Add(onSourceMagick);
            row.MagickOnVips.Add(onSourceMagick);
            row.VipsOnMagick.Add(onSourceVips);
            row.VipsOnVips.Add(onSourceVips);
            row.BetweenEngines.Add(Ssim(magick, vips));
            row.MagickBytes.Add(new FileInfo(byMagick).Length);
            row.VipsBytes.Add(new FileInfo(byVips).Length);
            row.Samples++;
        }

        return row;
    }

    private static void ScoreResize(Row row, string source, string byMagick, string byVips)
    {
        using var magick = new MagickImage(byMagick);
        using var vips = new MagickImage(byVips);
        foreach (var (output, onMagick, onVips) in new[] { (magick, row.MagickOnMagick, row.MagickOnVips), (vips, row.VipsOnMagick, row.VipsOnVips) })
        {
            using var magickReference = MagickReference(source, output.Width, output.Height);
            using var vipsReference = VipsReference(source, output.Width, output.Height);
            onMagick.Add(Ssim(output, magickReference));
            onVips.Add(Ssim(output, vipsReference));
        }

        if (magick.Width == vips.Width && magick.Height == vips.Height)
            row.BetweenEngines.Add(Ssim(magick, vips));
        row.MagickBytes.Add(new FileInfo(byMagick).Length);
        row.VipsBytes.Add(new FileInfo(byVips).Length);
        row.Samples++;
    }

    private static MagickImage MagickReference(string source, uint width, uint height)
    {
        var image = new MagickImage(source) { FilterType = FilterType.Lanczos };
        image.Resize(new MagickGeometry(width, height) { IgnoreAspectRatio = true });
        return image;
    }

    private static MagickImage VipsReference(string source, uint width, uint height)
    {
        using var full = VipsImage.NewFromFile(source);
        using var resized = full.Resize((double)width / full.Width, kernel: Enums.Kernel.Lanczos3, vscale: (double)height / full.Height);
        var image = new MagickImage(resized.PngsaveBuffer(compression: 1));
        if (image.Width != width || image.Height != height)
            throw new InvalidOperationException($"libvips resized {source} to {image.Width}x{image.Height}, not {width}x{height}.");
        return image;
    }

    private static double Ssim(MagickImage image, IMagickImage<float> reference)
    {
        using var left = Plain(image);
        using var right = Plain(reference);
        var value = left.Compare(right, ErrorMetric.StructuralSimilarity);
        return _similarityIsOne ? value : 1 - value;
    }

    // Eight-bit sRGB with no alpha and no profile, so only the pixels are compared.
    private static IMagickImage<float> Plain(IMagickImage<float> image)
    {
        var copy = image.Clone();
        copy.Strip();
        copy.HasAlpha = false;
        copy.ColorSpace = ColorSpace.sRGB;
        copy.Depth = 8;
        return copy;
    }

    private static IReadOnlyList<string> Spread(IReadOnlyList<string> files, int count)
    {
        if (files.Count <= count)
            return files;
        return Enumerable.Range(0, count).Select(index => files[(int)((long)index * files.Count / count)]).ToArray();
    }

    private static string Pair(List<double> values)
        => values.Count == 0 ? "n/a" : FormattableString.Invariant($"{values.Average():F4} ({values.Min():F4})");

    private static string Kb(List<long> bytes)
        => bytes.Count == 0 ? "n/a" : FormattableString.Invariant($"{bytes.Average() / 1024:F1} KB");
}
