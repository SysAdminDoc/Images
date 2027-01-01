using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using Images.Controls;
using Images.Localization;
using Images.Services;

namespace Images;

/// <summary>
/// V140-187: the picture alone, full screen on another monitor, while the controls stay in the main
/// window. It binds to the same view model, so navigation follows on its own, and the main window
/// hands it each zoom and pan through <see cref="ApplyView"/>. It never takes the keyboard from the
/// main window; Escape closes it once it's clicked, and so does the menu entry that opened it.
/// </summary>
public sealed class ProjectorWindow : Window
{
    private readonly ZoomPanImage _image = new()
    {
        IsHitTestVisible = false,
        Focusable = false,
        // Navigation keeps the view the main window last sent, which is what it shows too.
        PreserveViewOnSourceChange = true,
    };
    private readonly DisplayAwake _awake = new();

    public ProjectorWindow(MonitorService.MonitorInfo monitor, object viewModel)
    {
        Monitor = monitor;
        DataContext = viewModel;
        Title = Strings.Format(nameof(Strings.ProjectorWindowTitleFormat), monitor.DisplayNumber);
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Background = Brushes.Black;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = monitor.BoundsPhysical.Left;
        Top = monitor.BoundsPhysical.Top;
        Width = Math.Max(320, monitor.BoundsPhysical.Width);
        Height = Math.Max(240, monitor.BoundsPhysical.Height);
        Content = _image;

        foreach (var (property, path) in new (DependencyProperty, string)[]
                 {
                     (ZoomPanImage.SourceProperty, "CurrentImage"),
                     (ZoomPanImage.DrawingProperty, "CurrentDrawing"),
                     (ZoomPanImage.TilePyramidProperty, "CurrentTilePyramid"),
                     (ZoomPanImage.AnimationProperty, "CurrentAnimation"),
                     (ZoomPanImage.AnimationFrameIndexProperty, "CurrentAnimationFrameIndex"),
                     (ZoomPanImage.RotationProperty, "Rotation"),
                     (ZoomPanImage.FlipHorizontalProperty, "FlipHorizontal"),
                     (ZoomPanImage.FlipVerticalProperty, "FlipVertical"),
                     (ZoomPanImage.DontEnlargeSmallPicturesProperty, "DontEnlargeSmallPictures"),
                 })
        {
            _image.SetBinding(property, new Binding(path) { Mode = BindingMode.OneWay });
        }

        SourceInitialized += (_, _) =>
        {
            // Physical pixels, so the window lands on the right monitor whatever its scale.
            var hwnd = new WindowInteropHelper(this).Handle;
            var bounds = monitor.BoundsPhysical;
            SetWindowPos(hwnd, IntPtr.Zero, (int)bounds.Left, (int)bounds.Top, (int)bounds.Width, (int)bounds.Height, NoZOrder | NoActivate);
            WindowState = WindowState.Maximized;
        };
        Loaded += (_, _) => _awake.Hold();
        Closed += (_, _) => _awake.Release();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
                Close();
        };
    }

    public MonitorService.MonitorInfo Monitor { get; }

    /// <summary>True while Windows is asked to keep the screens on for it.</summary>
    internal bool KeepsDisplayAwake => _awake.IsHeld;

    internal ZoomPanImage Image => _image;

    public void ApplyView(SyncedView view) => _image.ApplySyncedView(view);

    /// <summary>The monitors a projector can go to: every one but the main window's own.</summary>
    public static IReadOnlyList<MonitorService.MonitorInfo> OtherMonitors(
        IReadOnlyList<MonitorService.MonitorInfo> monitors,
        string? currentDeviceName)
        => monitors
            .Where(monitor => !string.Equals(monitor.DeviceName, currentDeviceName, StringComparison.OrdinalIgnoreCase))
            .ToList();

    private const uint NoZOrder = 0x0004;
    private const uint NoActivate = 0x0010;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
}
