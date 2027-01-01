using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Images.Localization;

namespace Images.Services;

/// <summary>
/// Centralized shell launch helpers for files, URLs, settings URIs, and Explorer.
/// Callers own user-facing error text; this service owns process construction details.
/// </summary>
public static class ShellIntegration
{
    public static void OpenShellTarget(string target)
    {
        if (string.IsNullOrWhiteSpace(target))
            throw new ArgumentException(Strings.ShellIntegrationTargetRequired, nameof(target));

        Process.Start(new ProcessStartInfo
        {
            FileName = target,
            UseShellExecute = true,
        });
    }

    /// <summary>
    /// Opens a plain-text file in Notepad, started by its full path. LICENSE and NOTICE have no
    /// extension, so asking the shell would show the "How do you want to open this file?" picker.
    /// </summary>
    public static void OpenTextFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException(Strings.ShellIntegrationFilePathRequired, nameof(path));

        var fullPath = Path.GetFullPath(path);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException(Strings.Format(nameof(Strings.ShellIntegrationFileNotFoundFormat), fullPath), fullPath);

        var psi = new ProcessStartInfo
        {
            FileName = Path.Combine(Environment.SystemDirectory, "notepad.exe"),
            UseShellExecute = false,
        };
        psi.ArgumentList.Add(fullPath);
        Process.Start(psi);
    }

    public static void OpenFolder(string folderPath)
    {
        if (string.IsNullOrWhiteSpace(folderPath))
            throw new ArgumentException(Strings.ShellIntegrationFolderPathRequired, nameof(folderPath));

        var fullPath = Path.GetFullPath(folderPath);
        if (!Directory.Exists(fullPath))
            throw new DirectoryNotFoundException(Strings.Format(nameof(Strings.ShellIntegrationFolderNotFoundFormat), fullPath));

        var psi = CreateExplorerStartInfo();
        psi.ArgumentList.Add(fullPath);
        Process.Start(psi);
    }

    public static void RevealPathInExplorer(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException(Strings.ShellIntegrationPathRequired, nameof(path));

        var fullPath = Path.GetFullPath(path);
        if (File.Exists(fullPath) || Directory.Exists(fullPath))
        {
            SelectPath(fullPath);
            return;
        }

        var parent = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(parent) && Directory.Exists(parent))
        {
            OpenFolder(parent);
            return;
        }

        throw new FileNotFoundException(Strings.ShellIntegrationPathNotFound, fullPath);
    }

    private static void SelectPath(string fullPath)
    {
        if (TrySelectPathWithShellApi(fullPath))
            return;

        var psi = CreateExplorerStartInfo();
        psi.ArgumentList.Add("/select," + fullPath);
        Process.Start(psi);
    }

    internal static bool TrySelectPathWithShellApi(string fullPath)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        var hr = SHParseDisplayName(fullPath, IntPtr.Zero, out var pidl, 0, out _);
        if (hr < 0 || pidl == IntPtr.Zero)
            return false;

        try
        {
            hr = SHOpenFolderAndSelectItems(pidl, 0, IntPtr.Zero, 0);
            return hr >= 0;
        }
        finally
        {
            CoTaskMemFree(pidl);
        }
    }

    private static ProcessStartInfo CreateExplorerStartInfo()
        => new()
        {
            FileName = "explorer.exe",
            UseShellExecute = false,
        };

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(
        string pszName,
        IntPtr pbc,
        out IntPtr ppidl,
        uint sfgaoIn,
        out uint psfgaoOut);

    [DllImport("shell32.dll")]
    private static extern int SHOpenFolderAndSelectItems(
        IntPtr pidlFolder,
        uint cidl,
        IntPtr apidl,
        uint dwFlags);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr pv);
}
