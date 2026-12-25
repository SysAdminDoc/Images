using System.IO;
using ImageMagick;

namespace Images.Services;

/// <summary>
/// The JPEG preview a camera stores in its RAW files, read from a header ping instead of decoding
/// the sensor data. LibRaw picks the largest preview the file carries.
/// </summary>
internal static class RawEmbeddedPreview
{
    /// <summary>
    /// The preview, upright, when its long edge is at least <paramref name="minEdge"/>; otherwise
    /// null. With <paramref name="orSmaller"/>, a smaller preview comes back at its own size.
    /// </summary>
    public static MagickImage? TryRead(string path, int minEdge, bool orSmaller = false)
    {
        if (!ImageLoader.IsRawExtension(path))
            return null;

        try
        {
            var settings = new MagickReadSettings();
            settings.SetDefine(MagickFormat.Dng, "read-thumbnail", "true");
            using var raw = MagickSafeReader.Ping(path, settings);
            var jpeg = raw.GetProfile("dng:thumbnail")?.ToByteArray();
            return jpeg is { Length: > 0 } ? FromJpeg(jpeg, raw.Orientation, minEdge, orSmaller) : null;
        }
        catch (Exception ex) when (ex is MagickException or IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return null;
        }
    }

    internal static MagickImage? FromJpeg(byte[] jpeg, Orientation rawOrientation, int minEdge, bool orSmaller = false)
    {
        // A preview smaller than the tile isn't used. Checked from the header first, because the
        // size hint below makes libjpeg scale a small picture up as readily as a large one down.
        using (var stream = new MemoryStream(jpeg, writable: false))
        using (var header = MagickSafeReader.Ping(stream, ".jpg"))
        {
            var longEdge = (int)Math.Max(header.Width, header.Height);
            if (longEdge < minEdge)
            {
                if (!orSmaller)
                    return null;
                minEdge = longEdge;
            }
        }

        // Most cameras store a full-size preview; libjpeg can decode it at a fraction of its size
        // that still covers the tile, which is most of the time saved.
        var settings = new MagickReadSettings();
        settings.SetDefine(MagickFormat.Jpeg, "size", $"{minEdge}x{minEdge}");
        var preview = MagickSafeReader.Read(jpeg, ".jpg", settings);
        try
        {
            // Cameras store the preview the way the sensor faced, like the RAW data, unless the
            // preview carries a turn of its own.
            if (preview.Orientation is Orientation.Undefined or Orientation.TopLeft &&
                rawOrientation is not (Orientation.Undefined or Orientation.TopLeft))
                preview.Orientation = rawOrientation;
            preview.AutoOrient();

            if (Math.Max(preview.Width, preview.Height) >= minEdge)
                return preview;
        }
        catch
        {
            preview.Dispose();
            throw;
        }

        preview.Dispose();
        return null;
    }
}
