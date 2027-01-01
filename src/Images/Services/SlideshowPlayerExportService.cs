using System.Globalization;
using System.IO;
using System.Text;
using ImageMagick;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <param name="SecondsPerPicture">How long each picture stays up.</param>
/// <param name="Loop">Starts over after the last picture instead of stopping on it.</param>
/// <param name="MaxEdge">Pictures larger than this many pixels on their long side are shrunk to it.</param>
public sealed record SlideshowPlayerOptions(int SecondsPerPicture, bool Loop, int MaxEdge);

/// <param name="PictureCount">Pictures packed into the player.</param>
/// <param name="SkippedCount">Pictures that couldn't be read and were left out.</param>
/// <param name="Bytes">Size of the saved player.</param>
public sealed record SlideshowPlayerResult(int PictureCount, int SkippedCount, long Bytes);

/// <summary>
/// V30-34: packs pictures and the small Images.SlideshowPlayer.exe (embedded in this assembly) into
/// one program someone can run without Images. The pictures are appended to a copy of the player as
/// upright, metadata-free sRGB JPEGs (PNGs when they have transparency), followed by a key=value
/// manifest and a 20-byte trailer that the player's SlideshowPackage reads back.
/// </summary>
public static class SlideshowPlayerExportService
{
    internal const string PlayerResourceName = "Images.SlideshowPlayer.exe";
    internal const string Magic = "IMGSHOW1";
    private const int JpegQuality = 90;
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(SlideshowPlayerExportService));

    /// <summary>The player exe as built, or null when this build doesn't carry it.</summary>
    internal static byte[]? LoadPlayer()
    {
        using var stream = typeof(SlideshowPlayerExportService).Assembly.GetManifestResourceStream(PlayerResourceName);
        if (stream is null)
            return null;

        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }

    public static SlideshowPlayerResult Export(
        IReadOnlyList<string> photos,
        string outputPath,
        SlideshowPlayerOptions options,
        IProgress<int>? progress,
        CancellationToken cancellationToken)
    {
        var player = LoadPlayer() ?? throw new InvalidOperationException(Strings.SlideshowExportPlayerMissing);
        var folder = Path.GetDirectoryName(Path.GetFullPath(outputPath)) ?? throw new IOException(Strings.SlideshowExportNeedsExe);
        var partial = Path.Combine(folder, $".{Path.GetFileName(outputPath)}.{Guid.NewGuid():N}.partial");
        try
        {
            int packed;
            var skipped = 0;
            using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(player);
                var pictures = new List<(long Offset, int Length)>(photos.Count);
                for (var i = 0; i < photos.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var bytes = TryEncode(photos[i], options.MaxEdge);
                    if (bytes is null)
                    {
                        skipped++;
                    }
                    else
                    {
                        pictures.Add((output.Position, bytes.Length));
                        output.Write(bytes);
                    }

                    progress?.Report(i + 1);
                }

                if (pictures.Count == 0)
                    throw new InvalidDataException(Strings.SlideshowExportNothingReadable);

                var manifest = Encoding.UTF8.GetBytes(BuildManifest(options, pictures));
                var manifestOffset = output.Position;
                output.Write(manifest);
                output.Write(BitConverter.GetBytes(manifestOffset));
                output.Write(BitConverter.GetBytes(manifest.Length));
                output.Write(Encoding.ASCII.GetBytes(Magic));
                packed = pictures.Count;
            }

            cancellationToken.ThrowIfCancellationRequested();
            File.Move(partial, outputPath, overwrite: true);
            return new SlideshowPlayerResult(packed, skipped, new FileInfo(outputPath).Length);
        }
        finally
        {
            if (File.Exists(partial))
                File.Delete(partial);
        }
    }

    internal static string BuildManifest(SlideshowPlayerOptions options, IReadOnlyList<(long Offset, int Length)> pictures)
    {
        var manifest = new StringBuilder();
        manifest.Append("images-slideshow 1\n");
        manifest.Append(CultureInfo.InvariantCulture, $"interval-ms={Math.Clamp(options.SecondsPerPicture, 1, 3600) * 1000}\n");
        manifest.Append(CultureInfo.InvariantCulture, $"loop={(options.Loop ? "true" : "false")}\n");
        manifest.Append(CultureInfo.InvariantCulture, $"hint={OneLine(Strings.SlideshowExportPlayerHint)}\n");
        manifest.Append(CultureInfo.InvariantCulture, $"unreadable={OneLine(Strings.SlideshowExportPlayerUnreadable)}\n");
        foreach (var (offset, length) in pictures)
            manifest.Append(CultureInfo.InvariantCulture, $"picture={offset},{length}\n");
        return manifest.ToString();
    }

    /// <summary>
    /// Reads a picture the way the viewer shows it (upright, HDR tone-mapped) and writes it as a JPEG
    /// or PNG the player's GDI+ decoder reads. Location, camera and other metadata are left behind.
    /// </summary>
    internal static byte[]? TryEncode(string path, int maxEdge)
    {
        try
        {
            if (BackgroundDecodePolicy.GetHeldType(path) is { } heldType)
                throw new NotSupportedException(Strings.Format(nameof(Strings.SlideshowExportHeldTypeFormat), heldType));

            using var image = MagickSafeReader.Read(path);
            ToneMapService.ApplyIfNeeded(image, Path.GetExtension(path), ImageLoader.HdrToneMapOperator);
            image.AutoOrient();
            if (image.GetColorProfile() is not null)
                image.TransformColorSpace(ColorProfiles.SRGB);
            if (image.Width > maxEdge || image.Height > maxEdge)
                image.Resize(new MagickGeometry((uint)maxEdge, (uint)maxEdge) { IgnoreAspectRatio = false });

            image.Strip();
            image.Depth = 8;
            if (image.HasAlpha)
            {
                image.Format = MagickFormat.Png;
            }
            else
            {
                image.ColorSpace = ColorSpace.sRGB;
                image.Format = MagickFormat.Jpeg;
                image.Quality = JpegQuality;
            }

            return image.ToByteArray();
        }
        catch (Exception ex) when (ex is MagickException or IOException or UnauthorizedAccessException or NotSupportedException or InvalidDataException or ArgumentException or InvalidOperationException)
        {
            Log.LogWarning(ex, "Left a picture out of the slideshow player: {Path}", path);
            return null;
        }
    }

    private static string OneLine(string text) => text.Replace('\r', ' ').Replace('\n', ' ');
}
