using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <summary>
/// Decides when a picture that can be drawn at any size is worth drawing again for the current
/// zoom, and at which size. It waits until the zoom has settled, drops work the next zoom makes
/// pointless, and leaves the last picture up until the sharper one is ready.
/// Call it from one thread: the results come back on that thread too.
/// </summary>
internal sealed class ZoomRedraw<TPicture>(
    Func<RedrawSize, CancellationToken, Task<TPicture>> draw,
    Action<TPicture?> show,
    Func<TimeSpan, CancellationToken, Task>? wait = null)
    where TPicture : class
{
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(ZoomRedraw));

    private readonly Func<TimeSpan, CancellationToken, Task> _wait = wait ?? Task.Delay;
    private CancellationTokenSource? _pending;
    private RedrawSize? _wanted;
    private RedrawSize? _shown;

    /// <summary>
    /// Asks for the picture at this size, or for the original when null. Asking for the same size
    /// again changes nothing, so panning doesn't start the wait over.
    /// </summary>
    public void Request(RedrawSize? size)
    {
        if (size == _wanted)
            return;

        Cancel();
        _wanted = size;
        if (size is null)
            Show(null, null);
        else if (size != _shown)
            _ = DrawAsync(size.Value, (_pending = new CancellationTokenSource()).Token);
    }

    /// <summary>Forgets everything about the last picture. Use it when another one is opened.</summary>
    public void Reset()
    {
        Cancel();
        _wanted = null;
        Show(null, null);
    }

    private async Task DrawAsync(RedrawSize size, CancellationToken cancellation)
    {
        try
        {
            await _wait(ZoomRedraw.Delay, cancellation);
            var picture = await draw(size, cancellation);
            if (!cancellation.IsCancellationRequested)
                Show(picture, size);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            // The picture on screen is still right, only softer.
            Log.LogWarning(ex, "Couldn't redraw the picture at {Width}x{Height}", size.Width, size.Height);
        }
    }

    private void Show(TPicture? picture, RedrawSize? size)
    {
        if (_shown is null && size is null)
            return;

        _shown = size;
        show(picture);
    }

    private void Cancel()
    {
        _pending?.Cancel();
        _pending?.Dispose();
        _pending = null;
    }
}

/// <summary>A picture size in pixels.</summary>
internal readonly record struct RedrawSize(int Width, int Height);

internal static class ZoomRedraw
{
    /// <summary>How long the zoom has to stay put first.</summary>
    public static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(300);

    /// <summary>The most pixels a redrawn picture gets on its long side.</summary>
    public const int LongestSide = 8192;

    /// <summary>
    /// The size to redraw a picture at, or null when its own pixels are enough: it's shown at 100%
    /// or smaller, or it already has as many pixels as a redraw may have.
    /// </summary>
    /// <param name="width">The picture's own width in pixels.</param>
    /// <param name="height">The picture's own height in pixels.</param>
    /// <param name="shownWidth">How many screen pixels wide it's shown, including the part outside the window.</param>
    public static RedrawSize? GetSize(int width, int height, double shownWidth)
    {
        if (width <= 0 || height <= 0 || !double.IsFinite(shownWidth))
            return null;

        var zoom = Math.Min(shownWidth / width, (double)LongestSide / Math.Max(width, height));
        var size = new RedrawSize(Scale(width), Scale(height));
        return size.Width > width || size.Height > height ? size : null;

        int Scale(int side) => (int)Math.Max(1, Math.Round(side * zoom));
    }
}
