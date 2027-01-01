using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;
using System.Windows.Media;
using System.Windows;
using Images.Localization;
using Microsoft.Win32;

namespace Images.Services;

/// <summary>A monitor Windows can give its own wallpaper; <paramref name="Number"/> counts from the left.</summary>
public sealed record WallpaperMonitor(string Id, int Number);

/// <param name="FellBack">The one-monitor call failed and the picture went on every monitor.</param>
public sealed record WallpaperSetResult(string Path, bool FellBack);

public enum WallpaperLayout
{
    Fill,
    Fit,
    Span,
    Tile
}

/// <summary>
/// Sets the Windows desktop wallpaper via <c>SystemParametersInfo(SPI_SETDESKWALLPAPER)</c>.
/// Copies the source image to <c>%LOCALAPPDATA%\Images\wallpaper\current&lt;ext&gt;</c> so a later
/// rename / delete of the original doesn't break the desktop. No registry writes beyond
/// what <c>SPIF_UPDATEINIFILE</c> does internally.
/// </summary>
public static class WallpaperService
{
    private const int SPI_SETDESKWALLPAPER = 0x0014;
    private const int SPIF_UPDATEINIFILE  = 0x01;
    private const int SPIF_SENDWININICHANGE = 0x02;
    private const string DesktopRegistryPath = @"Control Panel\Desktop";
    private const string WallpaperStyleName = "WallpaperStyle";
    private const string TileWallpaperName = "TileWallpaper";

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(
        int uAction, int uParam, string lpvParam, int fuWinIni);

    // What Windows draws as a wallpaper by itself. Anything else (RAW, PSD, SVG, AVIF...) is
    // handed over as a PNG of the picture on screen (V140-223).
    private static readonly HashSet<string> WindowsShowable = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jpe", ".jfif", ".png", ".bmp", ".dib"
    };

    public static bool WindowsCanShow(string path) => WindowsShowable.Contains(Path.GetExtension(path));

    /// <summary>
    /// Sets <paramref name="imagePath"/> as the current wallpaper. Returns the path actually
    /// handed to the OS (the copied-to-LocalAppData version) on success. Throws
    /// <see cref="System.ComponentModel.Win32Exception"/> on SPI failure. When
    /// <paramref name="shown"/> is given (a format Windows can't draw, or a turned or edited
    /// picture), that frozen bitmap is saved as a PNG instead of copying the file.
    /// </summary>
    public static string SetFromFile(string imagePath, WallpaperLayout layout = WallpaperLayout.Fill, BitmapSource? shown = null)
        => SetFromFileCore(
            imagePath,
            layout,
            () => AppStorage.TryGetAppDirectory("wallpaper"),
            ApplyLayout,
            ApplyWallpaper,
            shown);

    internal static string SetFromFileCore(
        string imagePath,
        WallpaperLayout layout,
        Func<string?> getWallpaperDirectory,
        Action<WallpaperLayout> applyLayout,
        Action<string> applyWallpaper,
        BitmapSource? shown = null)
    {
        var sourcePath = Path.GetFullPath(imagePath);
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException(Strings.ShareImageFileNotFound, sourcePath);

        // Copy to a stable location so the wallpaper doesn't break if the user later renames
        // or deletes the source file from their folder.
        var wallpaperDir = getWallpaperDirectory()
            ?? throw new InvalidOperationException(Strings.WallpaperFolderFailed);

        // Single wallpaper slot — overwrite any prior one. "current" is enough of a handle for
        // Windows; we don't need to retain a history here.
        var stableTarget = Path.Combine(wallpaperDir, "current" + (shown is null ? Path.GetExtension(sourcePath) : ".png"));
        if (shown is null)
            CopyAtomically(sourcePath, stableTarget);
        else
            WriteAtomically(stableTarget, stream => EncodePng(shown, stream));

        applyLayout(layout);
        applyWallpaper(stableTarget);
        // Every monitor shows this one now, so the per-monitor copies go too.
        DeleteOtherSlots(wallpaperDir, stableTarget, "current.*");
        DeleteOtherSlots(wallpaperDir, stableTarget, "current-monitor-*");

        return stableTarget;
    }

    /// <summary>
    /// The monitors Windows can give their own wallpaper, left to right (V140-188). Empty when the
    /// interface isn't there; a monitor that was unplugged is left out.
    /// </summary>
    public static IReadOnlyList<WallpaperMonitor> GetMonitors()
    {
        try
        {
            var desktop = (IDesktopWallpaper)new DesktopWallpaperClass();
            try
            {
                var found = new List<(string Id, int Left)>();
                var count = desktop.GetMonitorDevicePathCount();
                for (uint i = 0; i < count; i++)
                {
                    try
                    {
                        var id = desktop.GetMonitorDevicePathAt(i);
                        var rect = desktop.GetMonitorRECT(id);
                        if (!string.IsNullOrEmpty(id) && rect.Right > rect.Left && rect.Bottom > rect.Top)
                            found.Add((id, rect.Left));
                    }
                    catch (COMException)
                    {
                        // Not attached right now.
                    }
                }

                return found
                    .OrderBy(monitor => monitor.Left)
                    .Select((monitor, index) => new WallpaperMonitor(monitor.Id, index + 1))
                    .ToArray();
            }
            finally
            {
                Marshal.ReleaseComObject(desktop);
            }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>
    /// Sets the picture on one monitor only (V140-188), with its own stored copy so the other
    /// monitors keep theirs. If Windows refuses the one-monitor call, the picture goes on every
    /// monitor the old way and the result says so.
    /// </summary>
    public static WallpaperSetResult SetOnMonitor(string imagePath, WallpaperMonitor monitor, BitmapSource? shown = null)
        => SetOnMonitorCore(
            imagePath,
            monitor,
            () => AppStorage.TryGetAppDirectory("wallpaper"),
            ApplyToMonitor,
            path =>
            {
                ApplyLayout(WallpaperLayout.Fill);
                ApplyWallpaper(path);
            },
            shown);

    internal static WallpaperSetResult SetOnMonitorCore(
        string imagePath,
        WallpaperMonitor monitor,
        Func<string?> getWallpaperDirectory,
        Action<string, string> applyToMonitor,
        Action<string> applyToAll,
        BitmapSource? shown = null)
    {
        var sourcePath = Path.GetFullPath(imagePath);
        if (!File.Exists(sourcePath))
            throw new FileNotFoundException(Strings.ShareImageFileNotFound, sourcePath);

        var wallpaperDir = getWallpaperDirectory()
            ?? throw new InvalidOperationException(Strings.WallpaperFolderFailed);
        var slot = MonitorSlot(monitor.Id);
        var stableTarget = Path.Combine(wallpaperDir, slot + (shown is null ? Path.GetExtension(sourcePath) : ".png"));
        if (shown is null)
            CopyAtomically(sourcePath, stableTarget);
        else
            WriteAtomically(stableTarget, stream => EncodePng(shown, stream));

        try
        {
            applyToMonitor(monitor.Id, stableTarget);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException or UnauthorizedAccessException or ArgumentException)
        {
            applyToAll(stableTarget);
            return new WallpaperSetResult(stableTarget, FellBack: true);
        }

        DeleteOtherSlots(wallpaperDir, stableTarget, slot + ".*");
        return new WallpaperSetResult(stableTarget, FellBack: false);
    }

    // A monitor's id is a device path; its hash makes a short, safe file name that stays the same.
    internal static string MonitorSlot(string monitorId)
        => "current-monitor-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(monitorId.ToUpperInvariant())))[..12].ToLowerInvariant();

    private static void ApplyToMonitor(string monitorId, string path)
    {
        var desktop = (IDesktopWallpaper)new DesktopWallpaperClass();
        try
        {
            desktop.SetWallpaper(monitorId, path);
        }
        finally
        {
            Marshal.ReleaseComObject(desktop);
        }
    }

    [ComImport, Guid("C2CF3110-460E-4fc1-B9D0-8A1C0C9CC4BD")]
    private class DesktopWallpaperClass;

    // Method order is the vtable order in ShObjIdl_core.h; the members after the last one used are left out.
    [ComImport, Guid("B92B56A9-8B55-4E14-9A89-0199BBB6F93B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDesktopWallpaper
    {
        void SetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string? monitorId, [MarshalAs(UnmanagedType.LPWStr)] string wallpaper);

        [return: MarshalAs(UnmanagedType.LPWStr)]
        string GetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string? monitorId);

        [return: MarshalAs(UnmanagedType.LPWStr)]
        string GetMonitorDevicePathAt(uint monitorIndex);

        uint GetMonitorDevicePathCount();

        WallpaperRect GetMonitorRECT([MarshalAs(UnmanagedType.LPWStr)] string monitorId);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WallpaperRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    /// <summary>
    /// The picture as the viewer shows it, turned by the view's rotation, frozen so it can be
    /// encoded off the UI thread. A drawing (SVG) is drawn at its own size, at most 8192 px.
    /// Null when there is nothing to draw. Call on the UI thread.
    /// </summary>
    public static BitmapSource? Rasterize(ImageSource? shown, double rotation)
    {
        BitmapSource? bitmap = shown as BitmapSource;
        if (bitmap is null && shown is not null && shown.Width > 0 && shown.Height > 0)
        {
            var scale = Math.Min(1.0, 8192 / Math.Max(shown.Width, shown.Height));
            var width = Math.Max(1, (int)Math.Round(shown.Width * scale));
            var height = Math.Max(1, (int)Math.Round(shown.Height * scale));
            var visual = new DrawingVisual();
            using (var context = visual.RenderOpen())
                context.DrawImage(shown, new Rect(0, 0, width, height));
            var target = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
            target.Render(visual);
            bitmap = target;
        }

        if (bitmap is null)
            return null;

        var turns = ((int)Math.Round(rotation / 90) % 4 + 4) % 4;
        BitmapSource result = turns == 0 ? bitmap : new TransformedBitmap(bitmap, new RotateTransform(turns * 90));
        if (!result.IsFrozen)
        {
            if (!result.CanFreeze)
                result = new WriteableBitmap(result);
            result.Freeze();
        }

        return result;
    }

    private static void EncodePng(BitmapSource bitmap, Stream stream)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        encoder.Save(stream);
    }

    private static void DeleteOtherSlots(string wallpaperDir, string kept, string pattern)
    {
        try
        {
            foreach (var old in Directory.EnumerateFiles(wallpaperDir, pattern))
            {
                if (!string.Equals(old, kept, StringComparison.OrdinalIgnoreCase))
                    File.Delete(old);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A copy left from an earlier wallpaper only takes space.
        }
    }

    public static string DisplayName(WallpaperLayout layout)
        => layout switch
        {
            WallpaperLayout.Fill => Strings.MainUiFill,
            WallpaperLayout.Fit => Strings.MainUiFit,
            WallpaperLayout.Span => Strings.Get("MainUiSpan"),
            WallpaperLayout.Tile => Strings.Get("MainUiTile"),
            _ => Strings.MainUiFill
        };

    public static bool TryParseLayout(string? value, out WallpaperLayout layout)
        => Enum.TryParse(value, ignoreCase: true, out layout) &&
           Enum.IsDefined(layout);

    internal static WallpaperRegistryStyle RegistryStyleFor(WallpaperLayout layout)
        => layout switch
        {
            WallpaperLayout.Fill => new("10", "0"),
            WallpaperLayout.Fit => new("6", "0"),
            WallpaperLayout.Span => new("22", "0"),
            WallpaperLayout.Tile => new("0", "1"),
            _ => new("10", "0")
        };

    private static void ApplyLayout(WallpaperLayout layout)
    {
        var style = RegistryStyleFor(layout);
        using var desktop = Registry.CurrentUser.OpenSubKey(DesktopRegistryPath, writable: true)
            ?? throw new InvalidOperationException(Strings.WallpaperKeyFailed);
        desktop.SetValue(WallpaperStyleName, style.WallpaperStyle, RegistryValueKind.String);
        desktop.SetValue(TileWallpaperName, style.TileWallpaper, RegistryValueKind.String);
    }

    private static void ApplyWallpaper(string stableTarget)
    {
        var ok = SystemParametersInfo(
            SPI_SETDESKWALLPAPER, 0, stableTarget,
            SPIF_UPDATEINIFILE | SPIF_SENDWININICHANGE);

        if (!ok)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }

    private static void CopyAtomically(string sourcePath, string stableTarget)
        => WriteAtomically(stableTarget, null, sourcePath);

    private static void WriteAtomically(string stableTarget, Action<Stream>? write, string? sourcePath = null)
    {
        var directory = Path.GetDirectoryName(stableTarget)
            ?? throw new IOException(Strings.WallpaperNoFolder);
        Directory.CreateDirectory(directory);

        var tempPath = Path.Combine(directory, $".images-wallpaper-{Guid.NewGuid():N}{Path.GetExtension(stableTarget)}.tmp");
        try
        {
            if (write is null)
            {
                File.Copy(sourcePath!, tempPath, overwrite: false);
            }
            else
            {
                using var stream = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                write(stream);
            }
            if (File.Exists(stableTarget))
                File.Replace(tempPath, stableTarget, null);
            else
                File.Move(tempPath, stableTarget);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch
            {
                // Best-effort cleanup; a failed temp delete leaves only a duplicate wallpaper copy.
            }
        }
    }
}

internal readonly record struct WallpaperRegistryStyle(string WallpaperStyle, string TileWallpaper);
