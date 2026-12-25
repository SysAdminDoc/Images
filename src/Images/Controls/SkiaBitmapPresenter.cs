using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SkiaSharp;
using SkiaSharp.Views.Desktop;
using SkiaSharp.Views.WPF;

namespace Images.Controls;

/// <summary>
/// Software Skia presenter for one static WPF bitmap. Decode and metadata ownership remain with
/// the existing image pipeline; this class only owns the premultiplied pixel copy used to paint.
/// </summary>
internal sealed class SkiaBitmapPresenter : SKElement
{
    private SKBitmap? _bitmap;
    private double _pixelAspect = 1;
    private bool _nearestNeighbor;
    private bool _paintPending;

    internal SkiaBitmapPresenter()
        => IsVisibleChanged += (_, e) =>
        {
            if ((bool)e.NewValue && _paintPending)
                InvalidateVisual();
        };

    internal bool HasBitmap => _bitmap is not null;

    internal bool SetSource(BitmapSource? source)
    {
        var replacement = source is null ? null : CopyToSkia(source);
        var previous = _bitmap;
        _bitmap = replacement;
        _pixelAspect = source is null ? 1 : PixelAspectOf(source);
        previous?.Dispose();
        InvalidateVisual();
        return replacement is not null;
    }

    internal void SetNearestNeighbor(bool nearestNeighbor)
    {
        if (_nearestNeighbor == nearestNeighbor)
            return;

        _nearestNeighbor = nearestNeighbor;
        InvalidateVisual();
    }

    // SKElement paints nothing while it is hidden or has no window, and showing it again doesn't
    // make it paint. A picture or size that arrived meanwhile would stay blank, so it paints as it
    // comes back, and only then: a return to fit with nothing changed costs no repaint.
    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        _paintPending = Visibility != Visibility.Visible || PresentationSource.FromVisual(this) is null;
    }

    protected override void OnPaintSurface(SKPaintSurfaceEventArgs e)
        => Draw(e.Surface.Canvas, e.Info, _bitmap, _nearestNeighbor, _pixelAspect);

    // The pointer belongs to the picture only. The letterbox around it stays with whatever is
    // behind the canvas, as it did when a WPF Image with uniform stretch drew every photo.
    protected override HitTestResult? HitTestCore(PointHitTestParameters hitTestParameters)
        => _bitmap is { Width: > 0, Height: > 0 } bitmap &&
           FitPicture(RenderSize.Width, RenderSize.Height, bitmap.Width, bitmap.Height, _pixelAspect).Contains(hitTestParameters.HitPoint)
            ? new PointHitTestResult(this, hitTestParameters.HitPoint)
            : null;

    /// <summary>
    /// How many times taller than wide one pixel of this bitmap is drawn: the ratio of its two
    /// resolutions, which only a fax page keeps apart (<see cref="Services.ImageLoader.KeepsPixelShape"/>).
    /// </summary>
    internal static double PixelAspectOf(BitmapSource source)
        => source.DpiX > 0 && source.DpiY > 0 && Math.Abs(source.DpiX - source.DpiY) >= 0.5 ? source.DpiX / source.DpiY : 1;

    /// <summary>
    /// The centred box a picture of this many pixels fills, scaled uniformly, inside a box of this
    /// size, each pixel <paramref name="pixelAspect"/> times taller than wide.
    /// </summary>
    internal static Rect FitPicture(double boxWidth, double boxHeight, int pixelWidth, int pixelHeight, double pixelAspect = 1)
    {
        var scale = Math.Min(boxWidth / pixelWidth, boxHeight / (pixelHeight * pixelAspect));
        var width = pixelWidth * scale;
        var height = pixelHeight * pixelAspect * scale;
        return new Rect((boxWidth - width) / 2, (boxHeight - height) / 2, width, height);
    }

    internal static void Draw(SKCanvas canvas, SKImageInfo target, SKBitmap? bitmap, bool nearestNeighbor, double pixelAspect = 1)
    {
        canvas.Clear(SKColors.Transparent);

        if (bitmap is not { Width: > 0, Height: > 0 } ||
            target.Width <= 0 || target.Height <= 0)
        {
            return;
        }

        var picture = FitPicture(target.Width, target.Height, bitmap.Width, bitmap.Height, pixelAspect);
        var destination = SKRect.Create((float)picture.X, (float)picture.Y, (float)picture.Width, (float)picture.Height);
        var sampling = nearestNeighbor
            ? new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None)
            : new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);

        canvas.DrawBitmap(bitmap, destination, sampling);
    }

    internal static SKBitmap CopyToSkia(BitmapSource source)
    {
        BitmapSource premultiplied = source.Format == PixelFormats.Pbgra32
            ? source
            : new FormatConvertedBitmap(source, PixelFormats.Pbgra32, null, 0);
        var stride = checked(premultiplied.PixelWidth * 4);
        var pixels = new byte[checked(stride * premultiplied.PixelHeight)];
        premultiplied.CopyPixels(pixels, stride, 0);

        var bitmap = new SKBitmap(new SKImageInfo(
            premultiplied.PixelWidth,
            premultiplied.PixelHeight,
            SKColorType.Bgra8888,
            SKAlphaType.Premul));
        if (bitmap.GetPixels() == IntPtr.Zero)
        {
            bitmap.Dispose();
            throw new InvalidOperationException("Skia could not allocate the static image surface.");
        }

        Marshal.Copy(pixels, 0, bitmap.GetPixels(), pixels.Length);
        return bitmap;
    }
}
