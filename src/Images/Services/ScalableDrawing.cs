using System.IO;
using System.Windows.Media.Imaging;

namespace Images.Services;

/// <summary>
/// A picture that can be drawn again at another size: an SVG kept the way it was read, so a file
/// that changed or went doesn't matter, or one page of a PDF, PostScript, EPS or AI file, drawn
/// again from the file as long as it hasn't changed.
/// </summary>
public sealed class ScalableDrawing
{
    // At the largest size a drawing takes up to two gigabytes while it's made, so only one is.
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);

    private readonly byte[] _bytes;
    private readonly string _extension;
    private readonly int _width;
    private readonly DocumentPage? _page;

    // A document can run to hundreds of megabytes, so it isn't kept like an SVG; its size and time
    // say whether the file is still the one on screen.
    private sealed record DocumentPage(string Path, int PageIndex, DateTime WrittenUtc, long Length);

    private ScalableDrawing(byte[] bytes, string extension, int width, DocumentPage? page = null)
    {
        _bytes = bytes;
        _extension = extension;
        _width = width;
        _page = page;
    }

    /// <summary>Returns null for a picture made of pixels.</summary>
    /// <param name="width">How many pixels wide the drawing is at its own size.</param>
    internal static ScalableDrawing? From(byte[] bytes, string extension, int width)
        => MagickSafeReader.IsSvg(extension) && width > 0 ? new ScalableDrawing(bytes, extension, width) : null;

    /// <summary>A document page drawn at <see cref="ViewDecoder.DocumentPreviewDpi"/>, or null when its file can't be read now.</summary>
    /// <param name="width">How many pixels wide that first picture of the page is.</param>
    internal static ScalableDrawing? FromDocumentPage(string path, int pageIndex, int width, int height)
    {
        if (width <= 0 || height <= 0)
            return null;

        try
        {
            var file = new FileInfo(path);
            return file.Exists
                ? new ScalableDrawing([], file.Extension, width, new DocumentPage(path, pageIndex, file.LastWriteTimeUtc, file.Length))
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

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
        var bitmap = _page is null ? DrawSvg(width) : DrawPage(_page, width);
        return invertColors ? ImageInvertService.Invert(bitmap) : bitmap;
    }

    private BitmapSource DrawSvg(int width)
    {
        using var image = MagickSafeReader.ReadSvg(_bytes, _extension, (double)width / _width);
        return ImageLoader.MagickToBitmap(image);
    }

    private BitmapSource DrawPage(DocumentPage page, int width)
    {
        var file = new FileInfo(page.Path);
        if (!file.Exists || file.LastWriteTimeUtc != page.WrittenUtc || file.Length != page.Length)
            throw new InvalidOperationException("The document changed after it was opened, so the page on screen stays.");

        return ImageLoader.DrawDocumentPage(page.Path, page.PageIndex, ViewDecoder.DocumentPreviewDpi * width / _width);
    }
}
