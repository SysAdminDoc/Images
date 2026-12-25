using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Images.Localization;
using Microsoft.Extensions.Logging;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace Images.Services;

/// <summary>The files handed to the share sheet, and whether any is a copy with its location taken out.</summary>
public sealed record SharePreparation(IReadOnlyList<string> Files, bool LocationLeftOut);

/// <summary>
/// V140-186: Windows' share sheet (Nearby Share, Phone Link, Mail and installed apps) for the photo
/// on screen or a gallery selection, through <c>IDataTransferManagerInterop</c>, the route Microsoft
/// documents for unpackaged WPF apps. Photos that carry a location go as copies without it, the
/// same rule as email drafts, and those copies are pruned after a week.
/// </summary>
public static class ShareSheetService
{
    public const int MaxFiles = 100;
    private static readonly TimeSpan CopyRetention = TimeSpan.FromDays(7);
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(ShareSheetService));
    private static readonly Guid DataTransferManagerIid = new(0xa5caee9b, 0x8708, 0x49d1, 0x8d, 0x36, 0x67, 0xd2, 0x5a, 0x8d, 0xa0, 0x0c);

    // One handler per window at a time, so a second Share doesn't attach the first one's files too.
    private static readonly Dictionary<IntPtr, (DataTransferManager Manager, Windows.Foundation.TypedEventHandler<DataTransferManager, DataRequestedEventArgs> Handler)> Handlers = [];

    private static readonly Lazy<bool> Supported = new(() =>
    {
        try
        {
            return DataTransferManager.IsSupported();
        }
        catch (Exception ex) when (ex is COMException or TypeLoadException or InvalidCastException)
        {
            return false;
        }
    });

    /// <summary>False on a Windows without the share sheet; the Share entry is hidden then.</summary>
    public static bool IsAvailable => Supported.Value;

    /// <summary>Opens the share sheet over <paramref name="owner"/> with the photos attached.</summary>
    public static async Task<SharePreparation> ShowAsync(Window owner, IReadOnlyList<string> photos)
    {
        ArgumentNullException.ThrowIfNull(owner);
        var hwnd = new WindowInteropHelper(owner).Handle;
        if (hwnd == IntPtr.Zero)
            throw new InvalidOperationException(Strings.ShareWindowNotReady);

        var prepared = await Task.Run(() => Prepare(photos, CopyDirectory(), DateTimeOffset.Now));
        var files = new List<IStorageItem>();
        foreach (var path in prepared.Files)
            files.Add(await StorageFile.GetFileFromPathAsync(path));

        var interop = DataTransferManager.As<IDataTransferManagerInterop>();
        var iid = DataTransferManagerIid;
        var manager = WinRT.MarshalInterface<DataTransferManager>.FromAbi(interop.GetForWindow(hwnd, ref iid));
        if (Handlers.Remove(hwnd, out var previous))
            previous.Manager.DataRequested -= previous.Handler;

        var title = prepared.Files.Count == 1
            ? Path.GetFileName(prepared.Files[0])
            : Strings.Format(nameof(Strings.ShareTitleManyFormat), prepared.Files.Count);
        Windows.Foundation.TypedEventHandler<DataTransferManager, DataRequestedEventArgs> handler = (_, args) =>
        {
            args.Request.Data.Properties.Title = title;
            args.Request.Data.Properties.ApplicationName = "Images";
            args.Request.Data.SetStorageItems(files, readOnly: true);
        };
        manager.DataRequested += handler;
        Handlers[hwnd] = (manager, handler);
        interop.ShowShareUIForWindow(hwnd);
        return prepared;
    }

    /// <summary>
    /// The files to share: each original as it is, or, when it carries a location, a copy without
    /// it in its own folder so the name stays the same. Older copies are deleted first.
    /// </summary>
    internal static SharePreparation Prepare(IReadOnlyList<string> photos, string copyDirectory, DateTimeOffset now)
    {
        Directory.CreateDirectory(copyDirectory);
        PruneOldCopies(copyDirectory, now);

        var files = new List<string>();
        var locationLeftOut = false;
        foreach (var photo in photos.Take(MaxFiles))
        {
            var source = Path.GetFullPath(photo);
            if (!File.Exists(source))
                throw new FileNotFoundException(Strings.ShareImageFileNotFound, source);

            var folder = Path.Combine(copyDirectory, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var copy = Path.Combine(folder, Path.GetFileName(source));
            if (EmailShareService.WriteCopyWithoutLocation(source, copy))
            {
                File.SetAttributes(copy, System.IO.FileAttributes.ReadOnly);
                files.Add(copy);
                locationLeftOut = true;
            }
            else
            {
                TryDeleteFolder(folder);
                files.Add(source);
            }
        }

        return new SharePreparation(files, locationLeftOut);
    }

    internal static void PruneOldCopies(string copyDirectory, DateTimeOffset now)
    {
        try
        {
            foreach (var folder in new DirectoryInfo(copyDirectory).EnumerateDirectories())
            {
                if (now - folder.CreationTimeUtc > CopyRetention)
                    TryDeleteFolder(folder.FullName);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.LogInformation(ex, "Old share copies were left for next time");
        }
    }

    private static string CopyDirectory()
        => AppStorage.TryGetAppDirectory("share") ?? Path.Combine(Path.GetTempPath(), "Images", "share");

    private static void TryDeleteFolder(string folder)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder))
                File.SetAttributes(file, System.IO.FileAttributes.Normal);
            Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.LogInformation(ex, "Couldn't delete share copy {Folder}", folder);
        }
    }

    [ComImport]
    [Guid("3A3DCD6C-3EAB-43DC-BCDE-45671CE800C8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IDataTransferManagerInterop
    {
        IntPtr GetForWindow(IntPtr appWindow, ref Guid riid);

        void ShowShareUIForWindow(IntPtr appWindow);
    }
}
