using System.IO;
using ImageMagick;
using Images.Services;
using NetVips;
using VipsImage = NetVips.Image;
using Vips = NetVips.NetVips;

namespace Images.Benchmarks;

/// <summary>
/// The four jobs, each done once by the app's own Magick.NET code and once by NetVips with the
/// same sizes, quality and format. "magick-hint" is the app's thumbnail recipe with a JPEG size
/// hint added, to show how much of the gap a one-line change closes.
/// </summary>
internal static class Workloads
{
    // The batch window's first preset: JPEG at quality 88, longest edge at most 2400 px.
    private static readonly BatchProcessorPreset WebCopy = BatchProcessorPreset.Defaults[0];
    private const int ThumbQuality = 80;

    public static string Warm(string engine)
    {
        switch (engine)
        {
            case "magick" or "magick-hint":
            {
                CodecRuntime.Configure();
                using var warm = new MagickImage(MagickColors.White, 1, 1);
                return $"{MagickNET.Version} ({MagickNET.Features.Trim()})";
            }
            case "vips":
            {
                // Loaders libvips marks untrusted stay off, as they would in the app.
                Vips.BlockUntrusted = true;
                using var warm = VipsImage.Black(1, 1);
                return $"libvips {Vips.Version(0)}.{Vips.Version(1)}.{Vips.Version(2)}, {Vips.Concurrency} threads";
            }
            default:
                throw new ArgumentException($"Unknown engine '{engine}'.");
        }
    }

    public static (int Files, long Bytes) Run(string engine, string workload, string input, string output, int concurrency)
    {
        switch (workload, engine)
        {
            case ("thumbs", "magick"):
                var cache = new ThumbnailCache(output, ThumbnailCache.DefaultThumbSize, ThumbnailCache.DefaultDiskCapBytes);
                foreach (var file in Inputs.Photos(input))
                {
                    if (cache.GenerateAndCache(file) is null)
                        throw new InvalidOperationException($"No thumbnail for {file}.");
                }
                return Count(output, "*.webp");

            case ("thumbs", "magick-hint"):
                foreach (var file in Inputs.Photos(input))
                    MagickHintedThumbnail(file, Path.Combine(output, Path.GetFileNameWithoutExtension(file) + ".webp"));
                return Count(output, "*.webp");

            case ("thumbs", "vips"):
                foreach (var file in Inputs.Photos(input))
                {
                    using var thumb = VipsImage.Thumbnail(
                        file, ThumbnailCache.DefaultThumbSize, height: ThumbnailCache.DefaultThumbSize, size: Enums.Size.Down);
                    thumb.Webpsave(
                        Path.Combine(output, Path.GetFileNameWithoutExtension(file) + ".webp"),
                        q: ThumbQuality,
                        keep: Enums.ForeignKeep.None);
                }
                return Count(output, "*.webp");

            case ("resize", "magick"):
                MagickBatch([Inputs.BigTiff(input)], output, concurrency: 1);
                return Count(output, "*.jpg");

            case ("resize", "vips"):
                VipsBatch([Inputs.BigTiff(input)], output, concurrency: 1);
                return Count(output, "*.jpg");

            case ("pyramid", "magick"):
                TileService.BuildPyramid(Inputs.BigTiff(input), cacheRoot: output);
                return Count(output, "*.webp");

            case ("pyramid", "vips"):
            {
                using var image = VipsImage.NewFromFile(Inputs.BigTiff(input), access: Enums.Access.Sequential);
                image.Dzsave(
                    Path.Combine(output, "pyramid"),
                    tileSize: TileService.DefaultTileSize,
                    overlap: TileService.DefaultOverlap,
                    suffix: $".webp[Q={ThumbQuality}]",
                    keep: Enums.ForeignKeep.None);
                return Count(output, "*.webp");
            }

            case ("batch", "magick"):
                MagickBatch(Inputs.BatchFiles(input), output, concurrency);
                return Count(output, "*.jpg");

            case ("batch", "vips"):
                VipsBatch(Inputs.BatchFiles(input), output, concurrency);
                return Count(output, "*.jpg");

            default:
                throw new ArgumentException($"No workload '{workload}' for engine '{engine}'.");
        }
    }

    private static void MagickHintedThumbnail(string file, string destination)
    {
        var size = (uint)ThumbnailCache.DefaultThumbSize;
        var settings = new MagickReadSettings { FrameIndex = 0, FrameCount = 1 };
        // libjpeg then decodes at 1/2, 1/4 or 1/8 scale, never below twice the thumbnail edge.
        settings.SetDefine(MagickFormat.Jpeg, "size", $"{size * 2}x{size * 2}");
        using var image = new MagickImage(file, settings);
        image.Resize(new MagickGeometry(size, size) { Greater = true });
        image.Strip();
        image.Quality = ThumbQuality;
        image.Write(destination, MagickFormat.WebP);
    }

    private static void MagickBatch(IReadOnlyList<string> files, string output, int concurrency)
    {
        // The batch window's own call, with the same file-level concurrency as the NetVips run.
        var result = new BatchProcessorService()
            .RunAsync(files, WebCopy, output, dryRun: false, maxConcurrency: concurrency)
            .GetAwaiter()
            .GetResult();
        if (result.FailedCount > 0)
            throw new InvalidOperationException(
                $"{result.FailedCount} batch items failed: {result.Items.First(item => !item.Success).Error}");
    }

    private static void VipsBatch(IReadOnlyList<string> files, string output, int concurrency)
    {
        Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = concurrency }, file =>
        {
            using var image = VipsImage.Thumbnail(file, WebCopy.MaxWidth, height: WebCopy.MaxHeight, size: Enums.Size.Down);
            image.Jpegsave(Path.Combine(output, Path.GetFileNameWithoutExtension(file) + ".jpg"), q: WebCopy.Quality);
        });
    }

    private static (int Files, long Bytes) Count(string output, string pattern)
    {
        var files = Directory.GetFiles(output, pattern, SearchOption.AllDirectories);
        return (files.Length, files.Sum(file => new FileInfo(file).Length));
    }
}
