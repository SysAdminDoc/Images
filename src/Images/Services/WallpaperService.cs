using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace Images.Services;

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
            throw new FileNotFoundException("Image file not found.", sourcePath);

        // Copy to a stable location so the wallpaper doesn't break if the user later renames
        // or deletes the source file from their folder.
        var wallpaperDir = getWallpaperDirectory()
            ?? throw new InvalidOperationException("Could not create a stable wallpaper folder.");

        // Single wallpaper slot — overwrite any prior one. "current" is enough of a handle for
        // Windows; we don't need to retain a history here.
        var stableTarget = Path.Combine(wallpaperDir, "current" + (shown is null ? Path.GetExtension(sourcePath) : ".png"));
        if (shown is null)
            CopyAtomically(sourcePath, stableTarget);
        else
            WriteAtomically(stableTarget, stream => EncodePng(shown, stream));

        applyLayout(layout);
        applyWallpaper(stableTarget);
        DeleteOtherSlots(wallpaperDir, stableTarget);

        return stableTarget;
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

    private static void DeleteOtherSlots(string wallpaperDir, string kept)
    {
        try
        {
            foreach (var old in Directory.EnumerateFiles(wallpaperDir, "current.*"))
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
            WallpaperLayout.Fill => "Fill",
            WallpaperLayout.Fit => "Fit",
            WallpaperLayout.Span => "Span",
            WallpaperLayout.Tile => "Tile",
            _ => "Fill"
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
            ?? throw new InvalidOperationException("Could not open the Windows wallpaper settings key.");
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
            ?? throw new IOException("Wallpaper destination has no directory.");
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
