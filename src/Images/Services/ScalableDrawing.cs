using System.Windows.Media.Imaging;

namespace Images.Services;

/// <summary>
/// An SVG kept the way it was read, so it can be drawn again at another size without going back to
/// a file that may have changed or gone.
/// </summary>
public sealed class ScalableDrawing
{
    // At the largest size a drawing takes up to two gigabytes while it's made, so only one is.
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);

    private readonly byte[] _bytes;
    private readonly string _extension;
    private readonly int _width;

    private ScalableDrawing(byte[] bytes, string extension, int width)
    {
        _bytes = bytes;
        _extension = extension;
        _width = width;
    }

    /// <summary>Returns null for a picture made of pixels.</summary>
    /// <param name="width">How many pixels wide the drawing is at its own size.</param>
    internal static ScalableDrawing? From(byte[] bytes, string extension, int width)
        => MagickSafeReader.IsSvg(extension) && width > 0 ? new ScalableDrawing(bytes, extension, width) : null;

    /// <summary>Draws it on another thread. A drawing that has started runs to its end.</summary>
    internal async Task<BitmapSource> DrawAsync(int width, bool invertColors, CancellationToken cancellation)
    {
        await OneAtATime.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            return await Task.Run(() => Draw(width, invertColors), cancellation).ConfigureAwait(false);
        }
        finally
        {
            OneAtATime.Release();
        }
    }

    internal BitmapSource Draw(int width, bool invertColors)
    {
        using var image = MagickSafeReader.ReadSvg(_bytes, _extension, (double)width / _width);
        var bitmap = ImageLoader.MagickToBitmap(image);
        return invertColors ? ImageInvertService.Invert(bitmap) : bitmap;
    }
}
