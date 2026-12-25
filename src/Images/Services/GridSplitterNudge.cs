using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Images.Services;

/// <summary>
/// Moves a tool window's divider without dragging it (WCAG 2.2 SC 2.5.7). The shared divider style
/// gives every GridSplitter a context menu with Move left and Move right, which step it the way its
/// own arrow-key handling does, so its column limits and flow direction apply unchanged.
/// </summary>
public static class GridSplitterNudge
{
    /// <summary>How many arrow-key steps one menu click moves the divider.</summary>
    internal const int StepsPerClick = 4;

    public static RoutedCommand MoveLeft { get; } = new(nameof(MoveLeft), typeof(GridSplitterNudge));

    public static RoutedCommand MoveRight { get; } = new(nameof(MoveRight), typeof(GridSplitterNudge));

    static GridSplitterNudge()
    {
        CommandManager.RegisterClassCommandBinding(
            typeof(GridSplitter),
            new CommandBinding(MoveLeft, (sender, _) => Move((GridSplitter)sender, Key.Left)));
        CommandManager.RegisterClassCommandBinding(
            typeof(GridSplitter),
            new CommandBinding(MoveRight, (sender, _) => Move((GridSplitter)sender, Key.Right)));
    }

    /// <summary>Sends the divider the arrow key, <see cref="StepsPerClick"/> times.</summary>
    internal static void Move(GridSplitter splitter, Key key)
    {
        if (PresentationSource.FromVisual(splitter) is not { } source)
            return;

        // Each step reads the columns' ActualWidth, which only changes after a layout pass.
        for (var step = 0; step < StepsPerClick; step++)
        {
            splitter.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, source, 0, key) { RoutedEvent = Keyboard.KeyDownEvent });
            splitter.UpdateLayout();
        }
    }
}
