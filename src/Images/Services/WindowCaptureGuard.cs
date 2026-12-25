using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <summary>
/// The "Keep Images out of screenshots and Recall" privacy setting, off by default. With it on,
/// every top-level window asks Windows to leave it out of captures (WDA_EXCLUDEFROMCAPTURE), so it
/// shows blank in Recall snapshots, screen sharing and other apps' screenshots, the user's own
/// included. Windows documents the flag for Recall:
/// https://learn.microsoft.com/en-us/windows/client-management/manage-recall
/// </summary>
internal static class WindowCaptureGuard
{
    internal const uint WdaNone = 0x0;
    internal const uint WdaExcludeFromCapture = 0x11;

    private static readonly ILogger Log = Images.Services.Log.Get(nameof(WindowCaptureGuard));
    private static bool _registered;

    public static bool Enabled { get; private set; }

    /// <summary>Call once on the UI thread at startup; every window loaded after it follows the setting.</summary>
    public static void Initialize(bool enabled)
    {
        if (!_registered)
        {
            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler(OnWindowLoaded));
            _registered = true;
        }

        SetEnabled(enabled);
    }

    /// <summary>Turns the guard on or off for every open window at once.</summary>
    public static void SetEnabled(bool enabled)
    {
        Enabled = enabled;
        if (Application.Current is not { } app || !app.Dispatcher.CheckAccess())
            return;

        foreach (Window window in app.Windows)
            Apply(window);
    }

    private static void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (Enabled && sender is Window window && ReferenceEquals(e.OriginalSource, window))
            Apply(window);
    }

    /// <summary>Sets the window's capture affinity to match the setting. False when it has no handle yet or Windows refused.</summary>
    internal static bool Apply(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero)
            return false;

        if (SetWindowDisplayAffinity(hwnd, Enabled ? WdaExcludeFromCapture : WdaNone))
            return true;

        // Windows 10 before 2004 knows only WDA_MONITOR; the window stays capturable there.
        Log.LogWarning("Windows refused the capture setting for a window (error {Error})", Marshal.GetLastWin32Error());
        return false;
    }

    internal static uint? GetAffinity(Window window)
    {
        var hwnd = new WindowInteropHelper(window).Handle;
        return hwnd != IntPtr.Zero && GetWindowDisplayAffinity(hwnd, out var affinity) ? affinity : null;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hWnd, uint dwAffinity);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowDisplayAffinity(IntPtr hWnd, out uint pdwAffinity);
}
