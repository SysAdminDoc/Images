using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace Images.Services;

/// <summary>
/// V140-323: <c>--remove-sandboxes</c>, run by the installer's uninstall and Scoop's
/// pre_uninstall, and by hand before a portable copy is deleted. Windows keeps a profile for every
/// AppContainer Images starts in (<c>Images.Sandbox.*</c>, <c>Images.Plugin.*</c>, and the
/// <c>Images.OfflineSandbox</c> older versions shared), and nothing removes them on its own. This
/// deletes the current user's, and takes their entries off the folders Images opened to them.
/// </summary>
internal static class SandboxCleanupService
{
    // Where Windows maps each AppContainer SID to its name (the moniker, always lower case).
    internal const string MappingsKey = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppContainer\Mappings";

    internal const string ImagesPrefix = "images.";

    private static readonly ILogger _log = Log.Get(nameof(SandboxCleanupService));

    internal sealed record Result(IReadOnlyList<string> Removed, IReadOnlyList<string> Failed, int EntriesTakenBack);

    /// <summary>The current user's AppContainer profiles, as (SID, moniker), from the registry.</summary>
    internal static IReadOnlyList<(string Sid, string Moniker)> ListProfiles()
    {
        var profiles = new List<(string, string)>();
        using var mappings = Registry.CurrentUser.OpenSubKey(MappingsKey);
        if (mappings is null)
            return profiles;
        foreach (var sid in mappings.GetSubKeyNames())
        {
            using var mapping = mappings.OpenSubKey(sid);
            if (mapping?.GetValue("Moniker") is string moniker && moniker.Length > 0)
                profiles.Add((sid, moniker));
        }

        return profiles;
    }

    /// <summary>
    /// Deletes every profile whose name starts with <paramref name="prefix"/>, then takes entries
    /// for those containers off <paramref name="grantRoots"/> and every folder and file below them.
    /// </summary>
    internal static Result RemoveAll(
        string prefix = ImagesPrefix,
        IEnumerable<string>? grantRoots = null,
        Func<IReadOnlyList<(string Sid, string Moniker)>>? listProfiles = null,
        Func<string, int>? deleteProfile = null)
    {
        var ours = (listProfiles ?? ListProfiles)()
            .Where(profile => profile.Moniker.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var sids = new HashSet<SecurityIdentifier>();
        foreach (var (sid, _) in ours)
        {
            try
            {
                sids.Add(new SecurityIdentifier(sid));
            }
            catch (ArgumentException)
            {
                // Not a SID: nothing on disk can name it.
            }
        }

        var removed = new List<string>();
        var failed = new List<string>();
        foreach (var (_, moniker) in ours)
        {
            var result = (deleteProfile ?? DeleteAppContainerProfile)(moniker);
            if (result >= 0)
                removed.Add(moniker);
            else
            {
                failed.Add(moniker);
                _log.LogWarning("Could not delete AppContainer profile {Name}: 0x{Result:X8}", moniker, result);
            }
        }

        var taken = 0;
        if (sids.Count > 0)
        {
            foreach (var root in (grantRoots ?? DefaultGrantRoots()).Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase))
                taken += TakeBackEntries(root, sids);
        }

        return new Result(removed, failed, taken);
    }

    /// <summary>The folders Images opens to its containers: the app's own, its data, and the work folders.</summary>
    internal static IEnumerable<string> DefaultGrantRoots()
    {
        yield return AppContext.BaseDirectory;
        if (AppStorage.PreferredAppDirectory() is { } data)
            yield return data;
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(local))
        {
            yield return Path.Combine(local, "Images");
            if (Path.GetDirectoryName(local) is { } appData)
                yield return Path.Combine(appData, "LocalLow", "Images");
        }

        yield return Path.Combine(Path.GetTempPath(), "Images");
    }

    // Removes explicit entries for these SIDs from the root and everything below it; junctions aren't followed.
    internal static int TakeBackEntries(string root, IReadOnlySet<SecurityIdentifier> sids)
    {
        var start = new DirectoryInfo(root);
        if (!start.Exists)
            return 0;

        var taken = 0;
        var pending = new Stack<DirectoryInfo>();
        pending.Push(start);
        while (pending.TryPop(out var folder))
        {
            taken += TakeBack(folder, sids);
            try
            {
                foreach (var entry in folder.EnumerateFileSystemInfos())
                {
                    if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                        continue;
                    if (entry is DirectoryInfo child)
                        pending.Push(child);
                    else
                        taken += TakeBack(entry, sids);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                _log.LogDebug(ex, "Could not list {Folder} while removing sandbox entries", folder.FullName);
            }
        }

        return taken;
    }

    private static int TakeBack(FileSystemInfo item, IReadOnlySet<SecurityIdentifier> sids)
    {
        try
        {
            FileSystemSecurity security = item is DirectoryInfo folder
                ? folder.GetAccessControl(AccessControlSections.Access)
                : ((FileInfo)item).GetAccessControl(AccessControlSections.Access);
            var named = security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .Where(rule => rule.IdentityReference is SecurityIdentifier sid && sids.Contains(sid))
                .ToList();
            if (named.Count == 0)
                return 0;
            foreach (var rule in named)
                security.RemoveAccessRuleSpecific(rule);
            if (item is DirectoryInfo directory)
                directory.SetAccessControl((DirectorySecurity)security);
            else
                ((FileInfo)item).SetAccessControl((FileSecurity)security);
            return named.Count;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException or PlatformNotSupportedException)
        {
            _log.LogDebug(ex, "Could not remove sandbox entries from {Path}", item.FullName);
            return 0;
        }
    }

    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int DeleteAppContainerProfile(string appContainerName);
}
