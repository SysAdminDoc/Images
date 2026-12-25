using System.Globalization;
using System.Windows;
using System.Windows.Media;
using Images.Services;

namespace Images.Controls;

/// <summary>
/// V140-182: outlines the parts of the picture a C2PA manifest says AI changed. Points are
/// fractions of the picture, placed through the canvas's own zoom, pan and rotation so the outline
/// stays on its spot. It never takes a click.
/// </summary>
public sealed class C2paRegionOverlay : FrameworkElement
{
    public static readonly DependencyProperty TargetProperty = DependencyProperty.Register(
        nameof(Target), typeof(ZoomPanImage), typeof(C2paRegionOverlay), new PropertyMetadata(null, OnTargetChanged));

    public static readonly DependencyProperty OutlinesProperty = DependencyProperty.Register(
        nameof(Outlines), typeof(IReadOnlyList<C2paRegionOutline>), typeof(C2paRegionOverlay),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public C2paRegionOverlay()
    {
        IsHitTestVisible = false;
        Focusable = false;
    }

    public ZoomPanImage? Target
    {
        get => (ZoomPanImage?)GetValue(TargetProperty);
        set => SetValue(TargetProperty, value);
    }

    public IReadOnlyList<C2paRegionOutline>? Outlines
    {
        get => (IReadOnlyList<C2paRegionOutline>?)GetValue(OutlinesProperty);
        set => SetValue(OutlinesProperty, value);
    }

    /// <summary>The outlines in this control's coordinates, as drawn. Exposed for tests.</summary>
    internal IReadOnlyList<(string? Name, IReadOnlyList<Point> Points)> PlacedOutlines()
    {
        if (Target is not { } target || Outlines is not { Count: > 0 } outlines ||
            !target.TryGetImagePixelSize(out var width, out var height))
        {
            return [];
        }

        var toView = target.GetImageToViewportMatrix();
        GeneralTransform toHere;
        try
        {
            toHere = target.TransformToVisual(this);
        }
        catch (InvalidOperationException)
        {
            // Not in the same window yet; nothing to place against.
            return [];
        }

        return outlines
            .Where(outline => outline.Points.Count >= 3)
            .Select(outline => (outline.Name, (IReadOnlyList<Point>)outline.Points
                .Select(point => toHere.Transform(toView.Transform(new Point(point.X * width, point.Y * height))))
                .ToList()))
            .ToList();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var placed = PlacedOutlines();
        if (placed.Count == 0)
            return;

        var accent = TryFindResource("AccentBrush") as Brush ?? Brushes.DeepSkyBlue;
        var halo = new Pen(new SolidColorBrush(Color.FromArgb(160, 0, 0, 0)), 4);
        var pen = new Pen(accent, 2) { DashStyle = DashStyles.Dash };
        halo.Freeze();
        pen.Freeze();
        var labelBrush = TryFindResource("TextBrush") as Brush ?? Brushes.White;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        foreach (var (label, points) in placed)
        {
            var figure = new PathFigure(points[0], points.Skip(1).Select(point => (PathSegment)new LineSegment(point, true)), closed: true);
            var geometry = new PathGeometry([figure]);
            geometry.Freeze();
            drawingContext.DrawGeometry(null, halo, geometry);
            drawingContext.DrawGeometry(null, pen, geometry);

            if (label is { } name)
            {
                var text = new FormattedText(name, CultureInfo.CurrentUICulture, FlowDirection, new Typeface("Segoe UI"), 12, labelBrush, dpi);
                var corner = new Point(points.Min(point => point.X), points.Min(point => point.Y) - text.Height - 4);
                drawingContext.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb(190, 0, 0, 0)), null,
                    new Rect(corner.X - 4, corner.Y - 1, text.Width + 8, text.Height + 2), 3, 3);
                drawingContext.DrawText(text, corner);
            }
        }
    }

    private static void OnTargetChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var overlay = (C2paRegionOverlay)d;
        if (e.OldValue is ZoomPanImage old)
            old.ViewChanged -= overlay.Target_ViewChanged;
        if (e.NewValue is ZoomPanImage target)
            target.ViewChanged += overlay.Target_ViewChanged;
        overlay.InvalidateVisual();
    }

    private void Target_ViewChanged(object? sender, EventArgs e) => InvalidateVisual();
}
