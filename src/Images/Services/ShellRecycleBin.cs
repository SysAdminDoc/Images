using System.IO;
using System.Runtime.InteropServices;
using Images.Localization;

namespace Images.Services;

/// <summary>Windows would have deleted the file for good instead of recycling it. Nothing was deleted.</summary>
internal sealed class NoRecycleBinException(string path)
    : IOException(Strings.Format(nameof(Strings.RecycleBinUnavailableFormat), path));

/// <summary>
/// Sends one file to the Recycle Bin and refuses anything that would be a permanent delete. Network
/// shares, USB sticks, a drive with its bin turned off and files too large for the bin have nothing
/// to restore from. The shell says so in PreDeleteItem, before it touches the file, so that callback
/// is the check rather than a guess from the drive type.
/// </summary>
internal static class ShellRecycleBin
{
    private const uint FOF_SILENT = 0x0004;
    private const uint FOF_NOCONFIRMATION = 0x0010;
    private const uint FOF_NOERRORUI = 0x0400;
    private const uint FOFX_SHOWELEVATIONPROMPT = 0x00040000;
    private const uint FOFX_RECYCLEONDELETE = 0x00080000;
    private const uint FOFX_ADDUNDORECORD = 0x20000000;
    private const uint TSF_DELETE_RECYCLE_IF_POSSIBLE = 0x80;
    private const int S_OK = 0;
    private const int E_ABORT = unchecked((int)0x80004004);
    private const int COPYENGINE_E_USER_CANCELLED = unchecked((int)0x80270000);

    /// <returns>Where the shell put the file inside the Recycle Bin, when it says.</returns>
    /// <exception cref="NoRecycleBinException">The file can't be recycled. It is still in place.</exception>
    /// <exception cref="IOException">The shell reported an error.</exception>
    public static string? Send(string path) => SendAll([path])[0];

    /// <summary>
    /// Sends files to the Recycle Bin in one shell operation, so Explorer's Undo Delete brings them
    /// all back together. Pass files from one folder: they share a Recycle Bin, so when there is none
    /// the first file stops the operation before anything is deleted.
    /// </summary>
    /// <returns>Where the shell put each file inside the Recycle Bin, in the order given, when it says.</returns>
    public static IReadOnlyList<string?> SendAll(IReadOnlyList<string> paths)
    {
        var fullPaths = paths.Select(path => Path.GetFullPath(path)).ToArray();
        var operation = (IFileOperation)new FileOperation();
        var items = new List<IShellItem>();
        try
        {
            operation.SetOperationFlags(
                FOF_SILENT | FOF_NOCONFIRMATION | FOF_NOERRORUI |
                FOFX_SHOWELEVATIONPROMPT | FOFX_RECYCLEONDELETE | FOFX_ADDUNDORECORD);

            var sink = new DeleteSink();
            foreach (var fullPath in fullPaths)
            {
                SHCreateItemFromParsingName(fullPath, IntPtr.Zero, typeof(IShellItem).GUID, out var item);
                items.Add(item);
                operation.DeleteItem(item, sink);
            }

            var result = operation.PerformOperations();

            if (sink.WouldDeletePermanently)
                throw new NoRecycleBinException(string.Join(", ", fullPaths));
            var error = sink.DeleteResult < 0 ? sink.DeleteResult : result;
            if (error is COPYENGINE_E_USER_CANCELLED)
                throw new OperationCanceledException(Strings.RecycleBinMoveCanceled);
            if (error < 0)
                throw new IOException(Marshal.GetExceptionForHR(error)?.Message, error);
            if (operation.GetAnyOperationsAborted() || fullPaths.Any(File.Exists))
                throw new OperationCanceledException(Strings.RecycleBinMoveCanceled);

            return fullPaths.Select(path => sink.RecycledPaths.GetValueOrDefault(path)
                ?? (fullPaths.Length == 1 ? sink.LastRecycledPath : null)).ToArray();
        }
        finally
        {
            foreach (var item in items) Marshal.ReleaseComObject(item);
            Marshal.ReleaseComObject(operation);
        }
    }

    /// <summary>
    /// Once a recycled file has been moved back out of the Recycle Bin, removes the bin's record of
    /// it (the "$I" file beside the "$R" one) so the bin doesn't list it any more.
    /// </summary>
    public static void ForgetRestoredItem(string recycledPath)
    {
        var name = Path.GetFileName(recycledPath);
        var folder = Path.GetDirectoryName(recycledPath);
        if (folder is null || name.Length <= 2 || !name.StartsWith("$R", StringComparison.OrdinalIgnoreCase))
            return;

        try
        {
            File.Delete(Path.Combine(folder, "$I" + name[2..]));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The bin then shows an entry it can't restore. The file itself is already back.
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(
        string path,
        IntPtr bindContext,
        [MarshalAs(UnmanagedType.LPStruct)] Guid interfaceId,
        out IShellItem item);

    private sealed class DeleteSink : IFileOperationProgressSink
    {
        public bool WouldDeletePermanently { get; private set; }
        public int DeleteResult { get; private set; }
        public string? LastRecycledPath { get; private set; }

        /// <summary>Where each file went, by the path it had before.</summary>
        public Dictionary<string, string> RecycledPaths { get; } = new(StringComparer.OrdinalIgnoreCase);

        public int PreDeleteItem(uint flags, IShellItem? item)
        {
            if ((flags & TSF_DELETE_RECYCLE_IF_POSSIBLE) != 0)
                return S_OK;

            WouldDeletePermanently = true;
            return E_ABORT;
        }

        public int PostDeleteItem(uint flags, IShellItem? item, int deleteResult, IShellItem? recycledItem)
        {
            // Keep the first failure of an operation with several files.
            if (DeleteResult >= 0)
                DeleteResult = deleteResult;
            if (recycledItem is not null && recycledItem.GetDisplayName(SIGDN_FILESYSPATH, out var name) >= 0)
            {
                LastRecycledPath = name;
                if (name is not null && item is not null && item.GetDisplayName(SIGDN_FILESYSPATH, out var source) >= 0 && source is not null)
                    RecycledPaths[source] = name;
            }
            return S_OK;
        }

        private const uint SIGDN_FILESYSPATH = 0x80058000;

        public int StartOperations() => S_OK;
        public int FinishOperations(int result) => S_OK;
        public int PreRenameItem(uint flags, IShellItem? item, string? newName) => S_OK;
        public int PostRenameItem(uint flags, IShellItem? item, string? newName, int result, IShellItem? created) => S_OK;
        public int PreMoveItem(uint flags, IShellItem? item, IShellItem? folder, string? newName) => S_OK;
        public int PostMoveItem(uint flags, IShellItem? item, IShellItem? folder, string? newName, int result, IShellItem? created) => S_OK;
        public int PreCopyItem(uint flags, IShellItem? item, IShellItem? folder, string? newName) => S_OK;
        public int PostCopyItem(uint flags, IShellItem? item, IShellItem? folder, string? newName, int result, IShellItem? created) => S_OK;
        public int PreNewItem(uint flags, IShellItem? folder, string? newName) => S_OK;
        public int PostNewItem(uint flags, IShellItem? folder, string? newName, string? template, uint attributes, int result, IShellItem? created) => S_OK;
        public int UpdateProgress(uint total, uint soFar) => S_OK;
        public int ResetTimer() => S_OK;
        public int PauseTimer() => S_OK;
        public int ResumeTimer() => S_OK;
    }

    [ComImport, Guid("3ad05575-8857-4850-9277-11b85bdb8e09")]
    private class FileOperation;

    // Method order is the vtable order in ShObjIdl_core.h. Only the members used here have real types.
    [ComImport, Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        void Advise(IntPtr sink, out uint cookie);
        void Unadvise(uint cookie);
        void SetOperationFlags(uint flags);
        void SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
        void SetProgressDialog(IntPtr dialog);
        void SetProperties(IntPtr properties);
        void SetOwnerWindow(IntPtr owner);
        void ApplyPropertiesToItem(IntPtr item);
        void ApplyPropertiesToItems(IntPtr items);
        void RenameItem(IntPtr item, IntPtr newName, IntPtr sink);
        void RenameItems(IntPtr items, IntPtr newName);
        void MoveItem(IntPtr item, IntPtr folder, IntPtr newName, IntPtr sink);
        void MoveItems(IntPtr items, IntPtr folder);
        void CopyItem(IntPtr item, IntPtr folder, IntPtr newName, IntPtr sink);
        void CopyItems(IntPtr items, IntPtr folder);
        void DeleteItem(IShellItem item, IFileOperationProgressSink sink);
        void DeleteItems(IntPtr items);
        void NewItem(IntPtr folder, uint attributes, IntPtr name, IntPtr template, IntPtr sink);
        [PreserveSig] int PerformOperations();
        [return: MarshalAs(UnmanagedType.Bool)] bool GetAnyOperationsAborted();
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        void BindToHandler(IntPtr bindContext, in Guid handler, in Guid interfaceId, out IntPtr result);
        void GetParent(out IShellItem parent);
        [PreserveSig] int GetDisplayName(uint kind, [MarshalAs(UnmanagedType.LPWStr)] out string? name);
        void GetAttributes(uint mask, out uint attributes);
        void Compare(IShellItem other, uint hint, out int order);
    }

    [ComImport, Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperationProgressSink
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int result);
        [PreserveSig] int PreRenameItem(uint flags, IShellItem? item, [MarshalAs(UnmanagedType.LPWStr)] string? newName);
        [PreserveSig] int PostRenameItem(uint flags, IShellItem? item, [MarshalAs(UnmanagedType.LPWStr)] string? newName, int result, IShellItem? created);
        [PreserveSig] int PreMoveItem(uint flags, IShellItem? item, IShellItem? folder, [MarshalAs(UnmanagedType.LPWStr)] string? newName);
        [PreserveSig] int PostMoveItem(uint flags, IShellItem? item, IShellItem? folder, [MarshalAs(UnmanagedType.LPWStr)] string? newName, int result, IShellItem? created);
        [PreserveSig] int PreCopyItem(uint flags, IShellItem? item, IShellItem? folder, [MarshalAs(UnmanagedType.LPWStr)] string? newName);
        [PreserveSig] int PostCopyItem(uint flags, IShellItem? item, IShellItem? folder, [MarshalAs(UnmanagedType.LPWStr)] string? newName, int result, IShellItem? created);
        [PreserveSig] int PreDeleteItem(uint flags, IShellItem? item);
        [PreserveSig] int PostDeleteItem(uint flags, IShellItem? item, int deleteResult, IShellItem? recycledItem);
        [PreserveSig] int PreNewItem(uint flags, IShellItem? folder, [MarshalAs(UnmanagedType.LPWStr)] string? newName);
        [PreserveSig] int PostNewItem(uint flags, IShellItem? folder, [MarshalAs(UnmanagedType.LPWStr)] string? newName, [MarshalAs(UnmanagedType.LPWStr)] string? template, uint attributes, int result, IShellItem? created);
        [PreserveSig] int UpdateProgress(uint total, uint soFar);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }
}
