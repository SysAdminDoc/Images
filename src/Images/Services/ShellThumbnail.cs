using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace Images.Services;

/// <summary>
/// The thumbnail Windows already holds for a file, used for an online-only cloud file so its tile
/// can show a picture without a download. Only the shell's thumbnail cache is asked: nothing is
/// extracted from the file, so the request can't start a download.
/// </summary>
internal static class ShellThumbnail
{
    private const int BiggerSizeOk = 0x1;       // SIIGBF_BIGGERSIZEOK
    private const int ThumbnailOnly = 0x8;      // SIIGBF_THUMBNAILONLY: never the file type's icon
    private const int InCacheOnly = 0x10;       // SIIGBF_INCACHEONLY: never extract from the file

    public static BitmapSource? TryGetCached(string path, int size)
    {
        var factoryId = typeof(IShellItemImageFactory).GUID;
        if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref factoryId, out var factory) != 0 || factory is null)
            return null;

        try
        {
            if (factory.GetImage(new Size2 { Width = size, Height = size }, BiggerSizeOk | ThumbnailOnly | InCacheOnly, out var bitmap) != 0 ||
                bitmap == IntPtr.Zero)
            {
                return null;
            }

            try
            {
                var source = Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                return source;
            }
            finally
            {
                DeleteObject(bitmap);
            }
        }
        catch (Exception ex) when (ex is COMException or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return null;
        }
        finally
        {
            Marshal.ReleaseComObject(factory);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Size2
    {
        public int Width;
        public int Height;
    }

    [ComImport]
    [Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(Size2 size, int flags, out IntPtr bitmap);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(
        string path,
        IntPtr bindContext,
        ref Guid interfaceId,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory? item);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr handle);
}
