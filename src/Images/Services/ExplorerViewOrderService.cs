using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace Images.Services;

/// <summary>
/// Reads how the File Explorer window showing a folder is sorted, so next and previous follow
/// what the person was just looking at. Only the sort and group columns are read (one call each
/// into Explorer), never the item list, which would cross into Explorer once per file.
/// </summary>
public static class ExplorerViewOrderService
{
    /// <summary>How long opening a file waits for Explorer before the saved sort applies.</summary>
    public static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(200);

    private static readonly ILogger Log = Images.Services.Log.Get(nameof(ExplorerViewOrderService));

    private static readonly Guid Storage = new("B725F130-47EF-101A-A5F1-02608C9EEBAC");
    internal static readonly ShellPropertyKey ItemNameDisplay = new(Storage, 10);
    internal static readonly ShellPropertyKey Size = new(Storage, 12);
    internal static readonly ShellPropertyKey DateModified = new(Storage, 14);
    internal static readonly ShellPropertyKey DateCreated = new(Storage, 15);
    internal static readonly ShellPropertyKey ItemTypeText = new(Storage, 4);
    internal static readonly ShellPropertyKey FileName = new(new Guid("41CF5AE0-F75A-4806-BD87-59C7D9248EB9"), 100);
    internal static readonly ShellPropertyKey ItemType = new(new Guid("28636AA6-953D-11D2-B5D6-00C04FD918D0"), 11);
    internal static readonly ShellPropertyKey FileExtension = new(new Guid("E4F10A3C-49E6-405D-8288-A23BD4EEAA6C"), 100);

    // Explorer's "Date" column (System.ItemDate) is a picture's capture date, and for a file
    // without one the earlier of its created and modified dates. "Date taken" is
    // System.Photo.DateTaken, and Explorer sorts a file without one before every capture date.
    internal static readonly ShellPropertyKey ItemDate = new(new Guid("F7DB74B4-4287-4103-AFBA-F1B13DCD75CF"), 100);
    internal static readonly ShellPropertyKey DateTaken = new(new Guid("14B81DA1-0135-4D31-96D9-6CBFC9671A99"), 36867);

    /// <summary>
    /// Starts reading the sort of the Explorer window that shows <paramref name="folder"/> on a
    /// thread of its own. The result is null when no window shows it or its sort has no match here.
    /// </summary>
    public static Task<DirectorySortMode?> ReadAsync(string folder)
    {
        var result = new TaskCompletionSource<DirectorySortMode?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                result.TrySetResult(Read(folder));
            }
            // This thread has no caller to hand an error to, and an escaped exception would end
            // the app, so every failure COM interop can raise becomes "no answer".
            catch (Exception ex) when (ex is ExternalException or InvalidCastException or InvalidComObjectException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.Reflection.TargetInvocationException)
            {
                Log.LogDebug(ex, "Could not read the Explorer sort for {Folder}", folder);
                result.TrySetResult(null);
            }
        })
        {
            IsBackground = true,
            Name = "Explorer view order"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task;
    }

    /// <summary>The answer when it came within <paramref name="timeout"/>, otherwise null.</summary>
    public static DirectorySortMode? TryGet(Task<DirectorySortMode?>? pending, TimeSpan? timeout = null)
    {
        if (pending is null)
            return null;
        return pending.Wait(timeout ?? Timeout) ? pending.Result : null;
    }

    /// <summary>
    /// The viewer sort that gives the same order as Explorer's sort column and grouping. Grouping
    /// decides the order first, so a group that has no match here gives no answer.
    /// </summary>
    internal static DirectorySortMode? Map(ShellPropertyKey sortKey, bool sortAscending, ShellPropertyKey groupKey, bool groupAscending)
    {
        if (groupKey != default)
            return IsTypeKey(groupKey) ? DirectorySortMode.ExtensionThenName : Map(groupKey, groupAscending);
        return Map(sortKey, sortAscending);
    }

    private static DirectorySortMode? Map(ShellPropertyKey key, bool ascending)
    {
        if (key == ItemNameDisplay || key == FileName)
            return ascending ? DirectorySortMode.ExplorerLike : DirectorySortMode.NameDescending;
        if (key == DateModified)
            return ascending ? DirectorySortMode.ModifiedOldest : DirectorySortMode.ModifiedNewest;
        if (key == DateCreated)
            return ascending ? DirectorySortMode.CreatedOldest : DirectorySortMode.CreatedNewest;
        if (key == ItemDate)
            return ascending ? DirectorySortMode.DateOldest : DirectorySortMode.DateNewest;
        if (key == DateTaken)
            return ascending ? DirectorySortMode.TakenOldest : DirectorySortMode.TakenNewest;
        if (key == Size)
            return ascending ? DirectorySortMode.SizeSmallest : DirectorySortMode.SizeLargest;
        return IsTypeKey(key) ? DirectorySortMode.ExtensionThenName : null;
    }

    private static bool IsTypeKey(ShellPropertyKey key)
        => key == ItemTypeText || key == ItemType || key == FileExtension;

    /// <summary>
    /// True when policy turns off Explorer's numeric file-name order (NoStrCmpLogical), so that
    /// "img10" sorts before "img2" there and should here too.
    /// </summary>
    internal static bool ReadNumbersSortAsText()
    {
        const string policy = @"Software\Microsoft\Windows\CurrentVersion\Policies\Explorer";
        try
        {
            foreach (var hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
            {
                using var key = hive.OpenSubKey(policy);
                if (key?.GetValue("NoStrCmpLogical") is int value)
                    return value != 0;
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
        {
            Log.LogDebug(ex, "Could not read the Explorer name-order policy");
        }

        return false;
    }

    private static DirectorySortMode? Read(string folder)
    {
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var type = Type.GetTypeFromCLSID(new Guid("9BA05972-F6A8-11CF-A442-00A0C90A8F39"), throwOnError: false);
        if (type is null || Activator.CreateInstance(type) is not IShellWindows windows)
            return null;

        DirectorySortMode? best = null;
        var bestDepth = int.MaxValue;
        try
        {
            var count = windows.Count;
            for (var index = 0; index < count; index++)
            {
                if (ReadWindow(windows.Item(index), target) is not { } found)
                    continue;

                // With the folder open in more than one window, the one nearest the top was most
                // likely the one just used.
                var depth = ZOrderDepth(found.Window);
                if (depth < bestDepth)
                {
                    best = found.Mode;
                    bestDepth = depth;
                }
            }
        }
        finally
        {
            Marshal.ReleaseComObject(windows);
        }

        return best;
    }

    private static (DirectorySortMode? Mode, IntPtr Window)? ReadWindow(object? window, string folder)
    {
        if (window is not IServiceProvider provider)
            return null;

        try
        {
            var service = TopLevelBrowser;
            var iid = typeof(IShellBrowser).GUID;
            if (provider.QueryService(ref service, ref iid, out var browserObject) != 0 || browserObject is not IShellBrowser browser)
                return null;
            if (browser.QueryActiveShellView(out var viewObject) != 0 || viewObject is not IFolderView2 view)
                return null;

            var persistIid = typeof(IPersistFolder2).GUID;
            if (view.GetFolder(ref persistIid, out var folderObject) != 0 || folderObject is not IPersistFolder2 persist)
                return null;
            if (!string.Equals(ReadPath(persist), folder, StringComparison.OrdinalIgnoreCase))
                return null;

            browser.GetWindow(out var hwnd);
            if (view.GetSortColumnCount(out var columns) != 0 || columns < 1)
                return (null, hwnd);

            // Raw buffers: the interop marshaler can't pass these structs to Explorer's proxy
            // (it asks for a type library that doesn't exist).
            var buffer = Marshal.AllocCoTaskMem(SortColumnSize);
            try
            {
                if (view.GetSortColumns(buffer, 1) != 0)
                    return (null, hwnd);
                var sortKey = ReadKey(buffer);
                var ascending = Marshal.ReadInt32(buffer, KeySize) > 0;

                var group = default(ShellPropertyKey);
                if (view.GetGroupBy(buffer, out var groupAscending) == 0)
                    group = ReadKey(buffer);
                return (Map(sortKey, ascending, group, groupAscending != 0), hwnd);
            }
            finally
            {
                Marshal.FreeCoTaskMem(buffer);
            }
        }
        finally
        {
            Marshal.ReleaseComObject(window);
        }
    }

    // PROPERTYKEY is a GUID and a 32-bit number; SORTCOLUMN adds a 32-bit direction.
    private const int KeySize = 20;
    private const int SortColumnSize = KeySize + 4;

    private static ShellPropertyKey ReadKey(IntPtr buffer)
    {
        var bytes = new byte[KeySize];
        Marshal.Copy(buffer, bytes, 0, KeySize);
        return new ShellPropertyKey(new Guid(bytes.AsSpan(0, 16)), BitConverter.ToUInt32(bytes, 16));
    }

    private static string? ReadPath(IPersistFolder2 persist)
    {
        if (persist.GetCurFolder(out var pidl) != 0 || pidl == IntPtr.Zero)
            return null;
        try
        {
            var path = new StringBuilder(32768);
            return SHGetPathFromIDListEx(pidl, path, path.Capacity, 0)
                ? Path.TrimEndingDirectorySeparator(path.ToString())
                : null;
        }
        finally
        {
            Marshal.FreeCoTaskMem(pidl);
        }
    }

    private static int ZOrderDepth(IntPtr window)
    {
        var root = GetAncestor(window, GaRoot);
        var depth = 0;
        for (var current = GetTopWindow(IntPtr.Zero); current != IntPtr.Zero && depth < 10_000; current = GetWindow(current, GwHwndNext), depth++)
        {
            if (current == root)
                return depth;
        }

        return int.MaxValue - 1;
    }

    private static readonly Guid TopLevelBrowser = new("4C96BE40-915C-11CF-99D3-00AA004AE837");
    private const uint GaRoot = 2;
    private const uint GwHwndNext = 2;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SHGetPathFromIDListEx(IntPtr pidl, StringBuilder path, int length, uint options);

    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    [DllImport("user32.dll")]
    private static extern IntPtr GetTopWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hwnd, uint command);

    [ComImport, Guid("85CB6900-4D95-11CF-960C-0080C7F4EE85"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface IShellWindows
    {
        int Count { get; }

        [return: MarshalAs(UnmanagedType.IDispatch)]
        object? Item([MarshalAs(UnmanagedType.Struct)] object index);
    }

    [ComImport, Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IServiceProvider
    {
        [PreserveSig]
        int QueryService(ref Guid service, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object? instance);
    }

    // The methods before QueryActiveShellView are listed only to keep the slots in order.
    [ComImport, Guid("000214E2-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellBrowser
    {
        [PreserveSig] int GetWindow(out IntPtr window);
        [PreserveSig] int ContextSensitiveHelp(int enterMode);
        [PreserveSig] int InsertMenusSB(IntPtr shared, IntPtr widths);
        [PreserveSig] int SetMenuSB(IntPtr shared, IntPtr oleMenu, IntPtr activeObject);
        [PreserveSig] int RemoveMenusSB(IntPtr shared);
        [PreserveSig] int SetStatusTextSB(IntPtr text);
        [PreserveSig] int EnableModelessSB(int enable);
        [PreserveSig] int TranslateAcceleratorSB(IntPtr message, ushort id);
        [PreserveSig] int BrowseObject(IntPtr pidl, uint flags);
        [PreserveSig] int GetViewStateStream(uint mode, out IntPtr stream);
        [PreserveSig] int GetControlWindow(uint id, out IntPtr window);
        [PreserveSig] int SendControlMsg(uint id, uint message, IntPtr wParam, IntPtr lParam, out IntPtr result);
        [PreserveSig] int QueryActiveShellView([MarshalAs(UnmanagedType.IUnknown)] out object? view);
    }

    // IFolderView's methods come first, then IFolderView2's up to GetSortColumns.
    [ComImport, Guid("1AF3A467-214F-4298-908E-06B03E0B39F9"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFolderView2
    {
        [PreserveSig] int GetCurrentViewMode(out uint mode);
        [PreserveSig] int SetCurrentViewMode(uint mode);
        [PreserveSig] int GetFolder(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object? folder);
        [PreserveSig] int Item(int index, out IntPtr pidl);
        [PreserveSig] int ItemCount(uint flags, out int count);
        [PreserveSig] int Items(uint flags, ref Guid iid, out IntPtr items);
        [PreserveSig] int GetSelectionMarkedItem(out int item);
        [PreserveSig] int GetFocusedItem(out int item);
        [PreserveSig] int GetItemPosition(IntPtr pidl, out long point);
        [PreserveSig] int GetSpacing(IntPtr point);
        [PreserveSig] int GetDefaultSpacing(out long point);
        [PreserveSig] int GetAutoArrange();
        [PreserveSig] int SelectItem(int item, uint flags);
        [PreserveSig] int SelectAndPositionItems(uint count, IntPtr pidls, IntPtr points, uint flags);
        [PreserveSig] int SetGroupBy(IntPtr key, int ascending);
        [PreserveSig] int GetGroupBy(IntPtr key, out int ascending);
        [PreserveSig] int SetViewProperty(IntPtr pidl, IntPtr key, IntPtr value);
        [PreserveSig] int GetViewProperty(IntPtr pidl, IntPtr key, IntPtr value);
        [PreserveSig] int SetTileViewProperties(IntPtr pidl, [MarshalAs(UnmanagedType.LPWStr)] string list);
        [PreserveSig] int SetExtendedTileViewProperties(IntPtr pidl, [MarshalAs(UnmanagedType.LPWStr)] string list);
        [PreserveSig] int SetText(int type, [MarshalAs(UnmanagedType.LPWStr)] string text);
        [PreserveSig] int SetCurrentFolderFlags(uint mask, uint flags);
        [PreserveSig] int GetCurrentFolderFlags(out uint flags);
        [PreserveSig] int GetSortColumnCount(out int count);
        [PreserveSig] int SetSortColumns(IntPtr columns, int count);
        [PreserveSig] int GetSortColumns(IntPtr columns, int count);
    }

    [ComImport, Guid("1AC3D9F0-175C-11D1-95BE-00609797EA4F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPersistFolder2
    {
        [PreserveSig] int GetClassID(out Guid classId);
        [PreserveSig] int Initialize(IntPtr pidl);
        [PreserveSig] int GetCurFolder(out IntPtr pidl);
    }
}

/// <summary>A Windows property key (PROPERTYKEY): the property set and the number within it.</summary>
public readonly record struct ShellPropertyKey(Guid FormatId, uint PropertyId);
