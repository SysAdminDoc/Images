using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace Images.Controls;

/// <summary>
/// Fixed-cell wrapping panel that realizes only the rows intersecting the vertical viewport.
/// WPF ships no virtualizing equivalent of <see cref="WrapPanel"/>; gallery tiles have a known
/// stride, so row-based recycling keeps layout deterministic while bounding thumbnail work.
/// </summary>
public sealed class VirtualizingWrapPanel : VirtualizingPanel, IScrollInfo
{
    public static readonly DependencyProperty ItemWidthProperty = DependencyProperty.Register(
        nameof(ItemWidth),
        typeof(double),
        typeof(VirtualizingWrapPanel),
        new FrameworkPropertyMetadata(190d, FrameworkPropertyMetadataOptions.AffectsMeasure),
        IsPositiveFinite);

    public static readonly DependencyProperty ItemHeightProperty = DependencyProperty.Register(
        nameof(ItemHeight),
        typeof(double),
        typeof(VirtualizingWrapPanel),
        new FrameworkPropertyMetadata(190d, FrameworkPropertyMetadataOptions.AffectsMeasure),
        IsPositiveFinite);

    private Size _extent;
    private Size _viewport;
    private Point _offset;
    private int _itemsPerRow = 1;

    public double ItemWidth
    {
        get => (double)GetValue(ItemWidthProperty);
        set => SetValue(ItemWidthProperty, value);
    }

    public double ItemHeight
    {
        get => (double)GetValue(ItemHeightProperty);
        set => SetValue(ItemHeightProperty, value);
    }

    internal int RealizedItemCount => InternalChildren.Count;

    protected override Size MeasureOverride(Size availableSize)
    {
        var owner = ItemsControl.GetItemsOwner(this);
        var itemCount = owner?.Items.Count ?? 0;
        var width = ResolveViewportWidth(availableSize.Width);
        var height = ResolveViewportHeight(availableSize.Height);

        _itemsPerRow = Math.Max(1, (int)Math.Floor(width / ItemWidth));
        var rowCount = itemCount == 0 ? 0 : (int)Math.Ceiling(itemCount / (double)_itemsPerRow);
        UpdateScrollInfo(new Size(width, rowCount * ItemHeight), new Size(width, height));

        if (itemCount == 0)
        {
            CleanupItems(0, -1);
            return new Size(width, height);
        }

        var firstVisibleRow = Math.Max(0, (int)Math.Floor(VerticalOffset / ItemHeight));
        var visibleRows = Math.Max(1, (int)Math.Ceiling(height / ItemHeight));
        const int cacheRows = 1;
        var firstIndex = Math.Max(0, (firstVisibleRow - cacheRows) * _itemsPerRow);
        var lastIndex = Math.Min(
            itemCount - 1,
            (firstVisibleRow + visibleRows + cacheRows) * _itemsPerRow - 1);

        RealizeItems(firstIndex, lastIndex);
        CleanupItems(firstIndex, lastIndex);

        return new Size(width, height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var owner = ItemsControl.GetItemsOwner(this);
        if (owner is null) return finalSize;

        foreach (UIElement child in InternalChildren)
        {
            var itemIndex = owner.ItemContainerGenerator.IndexFromContainer(child);
            if (itemIndex < 0) continue;

            var row = itemIndex / _itemsPerRow;
            var column = itemIndex % _itemsPerRow;
            child.Arrange(new Rect(
                column * ItemWidth,
                row * ItemHeight - VerticalOffset,
                ItemWidth,
                ItemHeight));
        }

        return finalSize;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        base.OnItemsChanged(sender, args);

        // The generator has already let go of these containers. Taking them out here keeps the
        // children in step with its list, which CleanupItems relies on. A reset clears them itself.
        if (args.Action is NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Replace)
            RemoveContainers(args.Position, args.ItemUICount);
        else if (args.Action == NotifyCollectionChangedAction.Move)
            RemoveContainers(args.OldPosition, args.ItemUICount);

        InvalidateMeasure();
    }

    private void RemoveContainers(GeneratorPosition position, int count)
    {
        var first = position.Offset > 0 ? position.Index + 1 : position.Index;
        if (count > 0 && first >= 0 && first + count <= InternalChildren.Count)
            RemoveInternalChildRange(first, count);
    }

    protected override void BringIndexIntoView(int index)
    {
        var owner = ItemsControl.GetItemsOwner(this);
        if (owner is null || index < 0 || index >= owner.Items.Count) return;

        var rowTop = (index / _itemsPerRow) * ItemHeight;
        var rowBottom = rowTop + ItemHeight;
        if (rowTop < VerticalOffset)
            SetVerticalOffset(rowTop);
        else if (rowBottom > VerticalOffset + ViewportHeight)
            SetVerticalOffset(rowBottom - ViewportHeight);
    }

    private void RealizeItems(int firstIndex, int lastIndex)
    {
        // Reading InternalChildren attaches the panel to its generator, and attaching throws away
        // every container made before it. Do it first, or the first tile loses its item.
        _ = InternalChildren;
        var generator = ItemContainerGenerator;
        if (generator is null) return;

        var startPosition = generator.GeneratorPositionFromIndex(firstIndex);
        var childIndex = startPosition.Offset == 0 ? startPosition.Index : startPosition.Index + 1;

        using var generation = generator.StartAt(
            startPosition,
            GeneratorDirection.Forward,
            allowStartAtRealizedItem: true);

        for (var itemIndex = firstIndex; itemIndex <= lastIndex; itemIndex++, childIndex++)
        {
            if (generator.GenerateNext(out _) is not UIElement child)
                break;

            // A recycled container isn't reported as newly realized, yet it still has to go back
            // into the panel and be prepared for its new item.
            if (childIndex >= InternalChildren.Count || !ReferenceEquals(InternalChildren[childIndex], child))
            {
                if (childIndex >= InternalChildren.Count)
                    AddInternalChild(child);
                else
                    InsertInternalChild(childIndex, child);
                generator.PrepareItemContainer(child);
            }

            child.Measure(new Size(ItemWidth, ItemHeight));
        }
    }

    private void CleanupItems(int firstIndex, int lastIndex)
    {
        var owner = ItemsControl.GetItemsOwner(this);
        if (owner is null) return;

        for (var childIndex = InternalChildren.Count - 1; childIndex >= 0; childIndex--)
        {
            var child = InternalChildren[childIndex];
            var itemIndex = owner.ItemContainerGenerator.IndexFromContainer(child);
            if (itemIndex >= firstIndex && itemIndex <= lastIndex) continue;

            var position = new GeneratorPosition(childIndex, 0);
            if (ItemContainerGenerator is IRecyclingItemContainerGenerator recyclingGenerator)
                recyclingGenerator.Recycle(position, 1);
            else
                ItemContainerGenerator.Remove(position, 1);
            RemoveInternalChildRange(childIndex, 1);
        }
    }

    private void UpdateScrollInfo(Size extent, Size viewport)
    {
        var changed = !AreClose(_extent.Width, extent.Width) ||
                      !AreClose(_extent.Height, extent.Height) ||
                      !AreClose(_viewport.Width, viewport.Width) ||
                      !AreClose(_viewport.Height, viewport.Height);

        _extent = extent;
        _viewport = viewport;
        _offset.X = 0;
        _offset.Y = CoerceVerticalOffset(_offset.Y);

        if (changed)
            ScrollOwner?.InvalidateScrollInfo();
    }

    private double ResolveViewportWidth(double availableWidth)
    {
        if (double.IsFinite(availableWidth) && availableWidth > 0)
            return availableWidth;
        if (ScrollOwner?.ViewportWidth is > 0 and < double.PositiveInfinity)
            return ScrollOwner.ViewportWidth;
        return Math.Max(ItemWidth, ActualWidth);
    }

    private double ResolveViewportHeight(double availableHeight)
    {
        if (double.IsFinite(availableHeight) && availableHeight > 0)
            return availableHeight;
        if (ScrollOwner?.ViewportHeight is > 0 and < double.PositiveInfinity)
            return ScrollOwner.ViewportHeight;
        return Math.Max(ItemHeight, ActualHeight);
    }

    private double CoerceVerticalOffset(double offset)
        => Math.Clamp(offset, 0, Math.Max(0, ExtentHeight - ViewportHeight));

    private static bool IsPositiveFinite(object value)
        => value is double number && double.IsFinite(number) && number > 0;

    private static bool AreClose(double left, double right)
        => Math.Abs(left - right) < 0.1;

    public bool CanHorizontallyScroll { get; set; }
    public bool CanVerticallyScroll { get; set; }
    public double ExtentWidth => _extent.Width;
    public double ExtentHeight => _extent.Height;
    public double ViewportWidth => _viewport.Width;
    public double ViewportHeight => _viewport.Height;
    public double HorizontalOffset => _offset.X;
    public double VerticalOffset => _offset.Y;
    public ScrollViewer? ScrollOwner { get; set; }

    public void LineUp() => SetVerticalOffset(VerticalOffset - ItemHeight);
    public void LineDown() => SetVerticalOffset(VerticalOffset + ItemHeight);
    public void LineLeft() { }
    public void LineRight() { }
    // ScrollViewer calls these once per wheel message whatever its size, so a fine wheel or a
    // touchpad would scroll three rows per tiny step. OnMouseWheel scales by the distance first;
    // these stay as the fallback for a wheel over the viewer outside the panel.
    public void MouseWheelUp() => SetVerticalOffset(VerticalOffset - ItemHeight * 3);
    public void MouseWheelDown() => SetVerticalOffset(VerticalOffset + ItemHeight * 3);
    public void MouseWheelLeft() { }
    public void MouseWheelRight() { }
    public void PageUp() => SetVerticalOffset(VerticalOffset - ViewportHeight);
    public void PageDown() => SetVerticalOffset(VerticalOffset + ViewportHeight);
    public void PageLeft() { }
    public void PageRight() { }
    public void SetHorizontalOffset(double offset) { }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
        if (e.Handled || e.Delta == 0 || ScrollOwner is null) return;

        // One notch (120) still scrolls three rows.
        SetVerticalOffset(VerticalOffset - ItemHeight * 3 * e.Delta / Mouse.MouseWheelDeltaForOneLine);
        e.Handled = true;
    }

    public void SetVerticalOffset(double offset)
    {
        var coerced = CoerceVerticalOffset(offset);
        if (AreClose(coerced, _offset.Y)) return;

        _offset.Y = coerced;
        ScrollOwner?.InvalidateScrollInfo();
        InvalidateMeasure();
    }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        var owner = ItemsControl.GetItemsOwner(this);
        if (owner is null) return rectangle;

        var container = ItemsControl.ContainerFromElement(owner, visual as DependencyObject);
        var index = container is null ? -1 : owner.ItemContainerGenerator.IndexFromContainer(container);
        if (index >= 0)
            BringIndexIntoView(index);
        return rectangle;
    }
}
