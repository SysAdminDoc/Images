using System.Collections;
using System.Collections.Specialized;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Images.Services;

/// <summary>
/// V140-185: drags pictures out to Explorer, a mail message or an editor. The drop is always a
/// copy; nothing here moves or deletes the source.
/// </summary>
public static class FileDragOut
{
    /// <summary>The files that still exist, as a file drop the receiving app copies, plus their paths as text.</summary>
    public static DataObject CreateData(IEnumerable<string> paths)
    {
        var files = new StringCollection();
        foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (File.Exists(path))
                files.Add(path);
        }

        var data = new DataObject();
        data.SetFileDropList(files);
        data.SetText(string.Join(Environment.NewLine, files.Cast<string>()));
        // Explorer reads this to copy rather than move within the same drive.
        data.SetData("Preferred DropEffect", new MemoryStream(BitConverter.GetBytes((int)DragDropEffects.Copy)));
        return data;
    }

    /// <summary>A tile that is part of a multi-selection drags the whole selection; any other tile drags itself.</summary>
    internal static IReadOnlyList<string> PathsToDrag(IList selected, object startItem, Func<object, string?> pathOf)
    {
        var items = selected.Count > 1 && selected.Contains(startItem)
            ? selected.Cast<object>()
            : [startItem];
        return items.Select(pathOf).OfType<string>().ToArray();
    }

    /// <summary>
    /// Lets the tiles of a list be dragged out. Pressing on a tile of a multi-selection keeps the
    /// selection until the button is released without a drag, so the whole selection can go.
    /// </summary>
    public static void Attach(ListBox list, Func<object, string?> pathOf)
    {
        Point? start = null;
        object? startItem = null;
        var keptSelection = false;

        list.PreviewMouseLeftButtonDown += (_, e) =>
        {
            start = e.GetPosition(list);
            startItem = ItemUnder(list, e.OriginalSource);
            keptSelection = startItem is not null &&
                            Keyboard.Modifiers == ModifierKeys.None &&
                            list.SelectedItems.Count > 1 &&
                            list.SelectedItems.Contains(startItem);
            if (keptSelection)
                e.Handled = true;
        };

        list.PreviewMouseLeftButtonUp += (_, _) =>
        {
            // A press without a drag still picks the one tile, as a click on a selection does.
            if (keptSelection && startItem is not null)
                list.SelectedItem = startItem;
            start = null;
            keptSelection = false;
        };

        list.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || start is null || startItem is null)
                return;

            var moved = e.GetPosition(list) - start.Value;
            if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;

            start = null;
            keptSelection = false;
            var paths = PathsToDrag(list.SelectedItems, startItem, pathOf);
            if (paths.Count > 0)
                DragDrop.DoDragDrop(list, CreateData(paths), DragDropEffects.Copy);
        };
    }

    /// <summary>Lets one element (a Light Table tile's name) drag its picture out.</summary>
    public static void AttachSingle(UIElement element, string path)
    {
        Point? start = null;
        element.PreviewMouseLeftButtonDown += (_, e) => start = e.GetPosition(element);
        element.PreviewMouseLeftButtonUp += (_, _) => start = null;
        element.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || start is null)
                return;

            var moved = e.GetPosition(element) - start.Value;
            if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;

            start = null;
            DragDrop.DoDragDrop(element, CreateData([path]), DragDropEffects.Copy);
        };
    }

    private static object? ItemUnder(ItemsControl list, object originalSource)
    {
        if (originalSource is not DependencyObject element ||
            ItemsControl.ContainerFromElement(list, element) is not { } container)
            return null;

        var item = list.ItemContainerGenerator.ItemFromContainer(container);
        return ReferenceEquals(item, DependencyProperty.UnsetValue) ? null : item;
    }
}
