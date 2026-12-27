using System.Globalization;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using Images.Services;

namespace Images.Controls;

public sealed class MapClusterEventArgs(MapCluster cluster) : EventArgs
{
    public MapCluster Cluster { get; } = cluster;
}

/// <summary>
/// Draws the optional Natural Earth shapes and the photo pins, grouped for the zoom level.
/// Dragging pans, the wheel zooms around the pointer, and a click on a dot picks it. All it draws
/// is already in memory: a frame reads no file, asks the catalog nothing and makes no request.
/// </summary>
public sealed class MapPane : FrameworkElement
{
    /// <summary>State and province lines start at this zoom; further out they only clutter.</summary>
    public const int StatesFromZoom = 4;

    private const double DragThreshold = 4;
    private const double SinglePinRadius = 6.5;
    private const double BadgeFontSize = 12;
    private const double FitMargin = 48;
    private const int FitMaxZoom = 12;

    // Dots never reach this far from their center, so a dot just outside the view still shows.
    private const double MaxBadgeRadius = 40;

    public static readonly DependencyProperty ClustersProperty = DependencyProperty.Register(
        nameof(Clusters), typeof(MapClusterIndex), typeof(MapPane),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((MapPane)d).OnClustersChanged()));

    public static readonly DependencyProperty ShapesProperty = DependencyProperty.Register(
        nameof(Shapes), typeof(NaturalEarthShapes), typeof(MapPane),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ZoomProperty = DependencyProperty.Register(
        nameof(Zoom), typeof(int), typeof(MapPane),
        new FrameworkPropertyMetadata(2, FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((MapPane)d).OnViewChanged(), (_, value) => MapClusterIndex.ClampZoom((int)value)));

    public static readonly DependencyProperty CenterProperty = DependencyProperty.Register(
        nameof(Center), typeof(Point), typeof(MapPane),
        new FrameworkPropertyMetadata(new Point(MapProjection.WorldSize / 2, MapProjection.WorldSize / 2), FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((MapPane)d).OnViewChanged(), (_, value) => ClampCenter((Point)value)));

    public static readonly DependencyProperty SelectedClusterProperty = DependencyProperty.Register(
        nameof(SelectedCluster), typeof(MapCluster?), typeof(MapPane),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));

    public static readonly DependencyProperty WaterBrushProperty = BrushProperty(nameof(WaterBrush));
    public static readonly DependencyProperty LandBrushProperty = BrushProperty(nameof(LandBrush));
    public static readonly DependencyProperty CoastBrushProperty = BrushProperty(nameof(CoastBrush));
    public static readonly DependencyProperty BorderLineBrushProperty = BrushProperty(nameof(BorderLineBrush));
    public static readonly DependencyProperty PinBrushProperty = BrushProperty(nameof(PinBrush));
    public static readonly DependencyProperty PinOutlineBrushProperty = BrushProperty(nameof(PinOutlineBrush));
    public static readonly DependencyProperty PinTextBrushProperty = BrushProperty(nameof(PinTextBrush));
    public static readonly DependencyProperty SelectionBrushProperty = BrushProperty(nameof(SelectionBrush));

    private readonly Dictionary<int, (Drawing Badge, double Radius)> _badges = [];
    private Pen? _coastPen;
    private Pen? _borderPen;
    private Pen? _statePen;
    private Pen? _selectionPen;
    private int _penZoom = -1;
    private Point _dragStart;
    private Point _dragLast;
    private bool _dragged;
    private bool _fitPending = true;

    public MapPane()
    {
        // The pane has no key handling of its own; the list of places beside it is the keyboard way in.
        Focusable = false;
        ClipToBounds = true;
    }

    /// <summary>A click on a dot, or <see cref="Pick"/>.</summary>
    public event EventHandler<MapClusterEventArgs>? ClusterInvoked;

    /// <summary>The zoom, the center or the size changed.</summary>
    public event EventHandler? ViewChanged;

    public MapClusterIndex? Clusters
    {
        get => (MapClusterIndex?)GetValue(ClustersProperty);
        set => SetValue(ClustersProperty, value);
    }

    public NaturalEarthShapes? Shapes
    {
        get => (NaturalEarthShapes?)GetValue(ShapesProperty);
        set => SetValue(ShapesProperty, value);
    }

    public int Zoom
    {
        get => (int)GetValue(ZoomProperty);
        set => SetValue(ZoomProperty, value);
    }

    /// <summary>The world point at the middle of the pane, in <see cref="MapProjection"/> units.</summary>
    public Point Center
    {
        get => (Point)GetValue(CenterProperty);
        set => SetValue(CenterProperty, value);
    }

    public MapCluster? SelectedCluster
    {
        get => (MapCluster?)GetValue(SelectedClusterProperty);
        set => SetValue(SelectedClusterProperty, value);
    }

    public Brush? WaterBrush { get => (Brush?)GetValue(WaterBrushProperty); set => SetValue(WaterBrushProperty, value); }
    public Brush? LandBrush { get => (Brush?)GetValue(LandBrushProperty); set => SetValue(LandBrushProperty, value); }
    public Brush? CoastBrush { get => (Brush?)GetValue(CoastBrushProperty); set => SetValue(CoastBrushProperty, value); }
    public Brush? BorderLineBrush { get => (Brush?)GetValue(BorderLineBrushProperty); set => SetValue(BorderLineBrushProperty, value); }
    public Brush? PinBrush { get => (Brush?)GetValue(PinBrushProperty); set => SetValue(PinBrushProperty, value); }
    public Brush? PinOutlineBrush { get => (Brush?)GetValue(PinOutlineBrushProperty); set => SetValue(PinOutlineBrushProperty, value); }
    public Brush? PinTextBrush { get => (Brush?)GetValue(PinTextBrushProperty); set => SetValue(PinTextBrushProperty, value); }
    public Brush? SelectionBrush { get => (Brush?)GetValue(SelectionBrushProperty); set => SetValue(SelectionBrushProperty, value); }

    /// <summary>The part of the world the pane shows, in <see cref="MapProjection"/> units.</summary>
    public Rect VisibleWorld
    {
        get
        {
            var scale = MapProjection.Scale(Zoom);
            var origin = Origin(scale);
            return new Rect(origin.X / scale, origin.Y / scale, RenderSize.Width / scale, RenderSize.Height / scale);
        }
    }

    public Point ToScreen(Point world)
    {
        var scale = MapProjection.Scale(Zoom);
        var origin = Origin(scale);
        return new Point(world.X * scale - origin.X, world.Y * scale - origin.Y);
    }

    public Point ToWorld(Point screen)
    {
        var scale = MapProjection.Scale(Zoom);
        var origin = Origin(scale);
        return new Point((screen.X + origin.X) / scale, (screen.Y + origin.Y) / scale);
    }

    /// <summary>The dots in view, biggest group first.</summary>
    public IReadOnlyList<MapCluster> VisibleClusters()
        => Clusters is { } index
            ? [.. index.Within(Zoom, VisibleWorld).OrderByDescending(cluster => cluster.Count).ThenBy(cluster => cluster.Index)]
            : [];

    /// <summary>The dot under a point of the pane, the top one where dots overlap.</summary>
    public MapCluster? ClusterAt(Point screen)
    {
        if (Clusters is not { } index)
            return null;

        var scale = MapProjection.Scale(Zoom);
        var reach = MaxBadgeRadius / scale;
        var world = ToWorld(screen);
        MapCluster? hit = null;
        foreach (var cluster in index.Within(Zoom, new Rect(world.X - reach, world.Y - reach, reach * 2, reach * 2)))
        {
            if ((ToScreen(cluster.World) - screen).Length <= BadgeFor(cluster.Count).Radius + 2)
                hit = cluster;
        }

        return hit;
    }

    /// <summary>Selects a dot and tells the owner, as a click on it does.</summary>
    public void Pick(MapCluster cluster)
    {
        SetCurrentValue(SelectedClusterProperty, cluster);
        ClusterInvoked?.Invoke(this, new MapClusterEventArgs(cluster));
    }

    /// <summary>Moves the view by a distance on screen; a positive X shows more of the east.</summary>
    public void PanBy(Vector screen)
    {
        var scale = MapProjection.Scale(Zoom);
        SetCurrentValue(CenterProperty, new Point(Center.X + screen.X / scale, Center.Y + screen.Y / scale));
    }

    /// <summary>Zooms in or out, keeping the world point under <paramref name="anchor"/> where it is.</summary>
    public void ZoomBy(int levels, Point? anchor = null)
    {
        var target = MapClusterIndex.ClampZoom(Zoom + levels);
        if (target == Zoom)
            return;

        var screen = anchor ?? new Point(RenderSize.Width / 2, RenderSize.Height / 2);
        var world = ToWorld(screen);
        var scale = MapProjection.Scale(target);
        SetCurrentValue(ZoomProperty, target);
        SetCurrentValue(CenterProperty, new Point(world.X - (screen.X - RenderSize.Width / 2) / scale, world.Y - (screen.Y - RenderSize.Height / 2) / scale));
    }

    /// <summary>
    /// V140-242: swaps in a fresh set of pins without moving the view, as when the catalog
    /// changes under an open map. The selection goes, since its group belongs to the old set.
    /// </summary>
    public void ReplaceClusters(MapClusterIndex clusters)
    {
        var fitStillPending = _fitPending;
        var zoom = Zoom;
        var center = Center;
        Clusters = clusters;
        if (fitStillPending)
            return;

        _fitPending = false;
        SetCurrentValue(ZoomProperty, zoom);
        SetCurrentValue(CenterProperty, center);
    }

    /// <summary>Shows every pin, as close in as they all fit.</summary>
    public void FitToPins()
    {
        if (RenderSize.Width <= 0 || RenderSize.Height <= 0)
        {
            _fitPending = true;
            return;
        }

        _fitPending = false;
        if (Clusters is not { Bounds: { IsEmpty: false } bounds })
        {
            SetCurrentValue(ZoomProperty, 2);
            SetCurrentValue(CenterProperty, new Point(MapProjection.WorldSize / 2, MapProjection.WorldSize / 2));
            return;
        }

        var zoom = MapClusterIndex.MinZoom;
        var room = new Size(Math.Max(1, RenderSize.Width - FitMargin * 2), Math.Max(1, RenderSize.Height - FitMargin * 2));
        while (zoom < FitMaxZoom &&
               bounds.Width * MapProjection.Scale(zoom + 1) <= room.Width &&
               bounds.Height * MapProjection.Scale(zoom + 1) <= room.Height)
        {
            zoom++;
        }

        SetCurrentValue(ZoomProperty, zoom);
        SetCurrentValue(CenterProperty, new Point(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2));
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new MapPaneAutomationPeer(this);

    protected override Size MeasureOverride(Size availableSize)
        => new(double.IsInfinity(availableSize.Width) ? 0 : availableSize.Width, double.IsInfinity(availableSize.Height) ? 0 : availableSize.Height);

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);
        if (_fitPending)
            FitToPins();
        OnViewChanged();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var size = RenderSize;
        // The water is drawn even when transparent, so the whole pane takes the pointer.
        drawingContext.DrawRectangle(WaterBrush ?? Brushes.Transparent, null, new Rect(size));
        if (size.Width <= 0 || size.Height <= 0)
            return;

        var zoom = Zoom;
        var scale = MapProjection.Scale(zoom);
        var origin = Origin(scale);
        var world = new Rect(origin.X / scale, origin.Y / scale, size.Width / scale, size.Height / scale);

        if (Shapes is { IsAvailable: true } shapes)
        {
            EnsurePens(zoom, scale);
            drawingContext.PushTransform(new MatrixTransform(scale, 0, 0, scale, -origin.X, -origin.Y));
            DrawLayer(drawingContext, shapes.Land, zoom, world, LandBrush, _coastPen);
            if (zoom >= StatesFromZoom)
                DrawLayer(drawingContext, shapes.States, zoom, world, null, _statePen);
            DrawLayer(drawingContext, shapes.Countries, zoom, world, null, _borderPen);
            drawingContext.Pop();
        }

        if (Clusters is not { } index)
            return;

        var reach = MaxBadgeRadius / scale;
        world.Inflate(reach, reach);
        foreach (var cluster in index.Within(zoom, world))
        {
            var (badge, _) = BadgeFor(cluster.Count);
            drawingContext.PushTransform(new TranslateTransform(cluster.World.X * scale - origin.X, cluster.World.Y * scale - origin.Y));
            drawingContext.DrawDrawing(badge);
            drawingContext.Pop();
        }

        if (SelectedCluster is { } selected && selected.Zoom == zoom)
        {
            _selectionPen ??= NewPen(SelectionBrush, 2.5);
            var radius = BadgeFor(selected.Count).Radius + 3.5;
            drawingContext.DrawEllipse(null, _selectionPen, new Point(selected.World.X * scale - origin.X, selected.World.Y * scale - origin.Y), radius, radius);
        }
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.Property.PropertyType == typeof(Brush) || e.Property == TextElement.FontFamilyProperty)
        {
            _badges.Clear();
            _penZoom = -1;
            _selectionPen = null;
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        _badges.Clear();
        InvalidateVisual();
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        _dragStart = _dragLast = e.GetPosition(this);
        _dragged = false;
        CaptureMouse();
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var position = e.GetPosition(this);
        if (!IsMouseCaptured)
        {
            Cursor = ClusterAt(position) is null ? null : Cursors.Hand;
            return;
        }

        if (!_dragged && (position - _dragStart).Length < DragThreshold)
            return;

        _dragged = true;
        PanBy(_dragLast - position);
        _dragLast = position;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);
        if (!IsMouseCaptured)
            return;

        ReleaseMouseCapture();
        if (!_dragged && ClusterAt(e.GetPosition(this)) is { } cluster)
            Pick(cluster);
        e.Handled = true;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        ZoomBy(e.Delta > 0 ? 1 : -1, e.GetPosition(this));
        e.Handled = true;
    }

    private static DependencyProperty BrushProperty(string name)
        => DependencyProperty.Register(name, typeof(Brush), typeof(MapPane), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    private static Point ClampCenter(Point center)
        => new(Math.Clamp(center.X, 0, MapProjection.WorldSize), Math.Clamp(center.Y, 0, MapProjection.WorldSize));

    private static void DrawLayer(DrawingContext drawingContext, MapShapeLayer? layer, int zoom, Rect world, Brush? fill, Pen? pen)
    {
        if (layer is null || (fill is null && pen is null))
            return;

        foreach (var shape in layer.Shapes)
        {
            if (shape.Bounds.IntersectsWith(world))
                drawingContext.DrawGeometry(layer.IsFilled ? fill : null, pen, shape.GeometryFor(zoom));
        }
    }

    private static Pen? NewPen(Brush? brush, double thickness)
    {
        if (brush is null)
            return null;

        var pen = new Pen(brush, thickness) { LineJoin = PenLineJoin.Round };
        if (pen.CanFreeze)
            pen.Freeze();
        return pen;
    }

    private Point Origin(double scale)
        => new(Center.X * scale - RenderSize.Width / 2, Center.Y * scale - RenderSize.Height / 2);

    private void OnClustersChanged()
    {
        SetCurrentValue(SelectedClusterProperty, null);
        FitToPins();
    }

    private void OnViewChanged()
    {
        if (SelectedCluster is { } selected && selected.Zoom != Zoom)
            SetCurrentValue(SelectedClusterProperty, null);
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    // The shapes are drawn in world units, so their lines are thinned by the zoom to stay one DIP.
    private void EnsurePens(int zoom, double scale)
    {
        if (_penZoom == zoom)
            return;

        _penZoom = zoom;
        _coastPen = NewPen(CoastBrush, 1 / scale);
        _borderPen = NewPen(BorderLineBrush, 1 / scale);
        _statePen = NewPen(BorderLineBrush, 0.5 / scale);
    }

    // One frozen drawing per count, made once: a frame only places them.
    private (Drawing Badge, double Radius) BadgeFor(int count)
    {
        if (_badges.TryGetValue(count, out var known))
            return known;

        var group = new DrawingGroup();
        double radius;
        using (var context = group.Open())
        {
            var outline = NewPen(PinOutlineBrush, 1.5);
            if (count == 1)
            {
                radius = SinglePinRadius;
                context.DrawEllipse(PinBrush, outline, new Point(), radius, radius);
            }
            else
            {
                var text = new FormattedText(
                    count.ToString("N0", CultureInfo.CurrentCulture),
                    CultureInfo.CurrentCulture,
                    FlowDirection.LeftToRight,
                    new Typeface(TextElement.GetFontFamily(this), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
                    BadgeFontSize,
                    PinTextBrush ?? Brushes.Transparent,
                    VisualTreeHelper.GetDpi(this).PixelsPerDip);
                radius = Math.Min(MaxBadgeRadius, Math.Max(11 + 3 * Math.Log10(count), text.Width / 2 + 5));
                context.DrawEllipse(PinBrush, outline, new Point(), radius, radius);
                context.DrawText(text, new Point(-text.Width / 2, -text.Height / 2));
            }
        }

        // Theme brushes that can't be frozen keep the drawing unfrozen; it is only drawn on this thread.
        if (group.CanFreeze)
            group.Freeze();
        return _badges[count] = (group, radius);
    }

    private sealed class MapPaneAutomationPeer(MapPane owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Pane;

        protected override string GetClassNameCore() => nameof(MapPane);
    }
}
