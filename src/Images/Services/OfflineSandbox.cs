using System.Collections.Concurrent;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace Images.Services;

/// <summary>
/// An AppContainer that one sandboxed tool's programs run in (V140-107). It holds no capabilities,
/// so Windows refuses every network connection made from inside it, loopback included, and the
/// program reaches only what names the container or all application packages in its access list:
/// the Windows and Program Files folders, plus the folders <see cref="Allow"/> opens to it.
/// Creating a container is a per-user operation and needs no administrator rights.
/// V140-301: every tool has a container of its own, so a folder opened to one tool (a script run's,
/// OpenImageIO's, a plugin's) stays closed to the others, running or not. Older versions ran every
/// tool in one container, Images.OfflineSandbox; nothing starts in it now, so what was opened to it
/// is open to no tool.
/// </summary>
internal sealed class OfflineSandbox
{
    private const int AlreadyExists = unchecked((int)0x800700B7);
    private const string PluginPrefix = "Images.Plugin.";
    // The longest container name Windows takes.
    private const int MaxNameLength = 64;
    private static readonly SecurityIdentifier AllApplicationPackages = new("S-1-15-2-1");
    private static readonly Lazy<SecurityIdentifier?> LegacySid = new(() => DeriveSid("Images.OfflineSandbox"), LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly ConcurrentDictionary<string, OfflineSandbox> PluginSandboxes = new(StringComparer.Ordinal);
    private static readonly object AclLock = new();

    private readonly string _displayName;
    private readonly string _description;
    private readonly Lazy<SecurityIdentifier> _sid;

    private OfflineSandbox(string name, string displayName, string description)
    {
        Name = name;
        _displayName = displayName;
        _description = description;
        _sid = new Lazy<SecurityIdentifier>(CreateOrOpen, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>C# script actions (<see cref="ScriptActionService"/>).</summary>
    public static OfflineSandbox Scripts { get; } = new("Images.Sandbox.Scripts", "Images scripts", "Runs the Images scripts you turn on, without network access.");

    /// <summary>oiiotool and idiff (<see cref="OiioToolRuntime"/>).</summary>
    public static OfflineSandbox OpenImageIO { get; } = new("Images.Sandbox.OpenImageIO", "Images OpenImageIO", "Runs OpenImageIO for Images, without network access.");

    /// <summary>The G'MIC command line (<see cref="GmicRuntime"/>).</summary>
    public static OfflineSandbox Gmic { get; } = new("Images.Sandbox.Gmic", "Images G'MIC", "Runs G'MIC filters for Images, without network access.");

    /// <summary>The picture quality scorers (<see cref="PerceptualScoreService"/>).</summary>
    public static OfflineSandbox Scores { get; } = new("Images.Sandbox.Scores", "Images quality scores", "Runs the picture quality scorers for Images, without network access.");

    /// <summary>The decode hosts that open pictures (<see cref="DecodeHostPool"/>).</summary>
    public static OfflineSandbox DecodeHost { get; } = new("Images.Sandbox.DecodeHost", "Images decoder", "Decodes pictures for Images, without network access.");

    /// <summary>c2patool, which reads Content Credentials (<see cref="C2paToolRuntime"/>).</summary>
    public static OfflineSandbox C2pa { get; } = new("Images.Sandbox.C2pa", "Images Content Credentials", "Reads Content Credentials for Images, without network access.");

    /// <summary>jpegtran, which turns and crops JPEGs without re-encoding (<see cref="JpegTranTransformService"/>).</summary>
    public static OfflineSandbox JpegTran { get; } = new("Images.Sandbox.JpegTran", "Images jpegtran", "Turns and crops JPEG photos for Images, without network access.");

    /// <summary>Hugin's tools, which stitch panoramas and merge brackets from copies (<see cref="HuginRuntime"/>, V140-374).</summary>
    public static OfflineSandbox Hugin { get; } = new("Images.Sandbox.Hugin", "Images Hugin", "Stitches and merges photos with Hugin for Images, without network access.");

    /// <summary>The container of one export plugin, by its manifest id: plugins don't share one either.</summary>
    public static OfflineSandbox ForPlugin(string id)
        => PluginSandboxes.GetOrAdd(
            id.ToLowerInvariant(),
            static key => new(PluginContainerName(key), "Images plugin " + key, "Runs the Images plugin " + key + ", without network access."));

    /// <summary>A plugin's container name: its id when that fits in Windows' 64 characters, else a hash of it.</summary>
    internal static string PluginContainerName(string id)
    {
        var name = PluginPrefix + id;
        return name.Length <= MaxNameLength
            ? name
            : PluginPrefix + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..(MaxNameLength - PluginPrefix.Length)];
    }

    /// <summary>The name Windows derives the container's SID from.</summary>
    public string Name { get; }

    /// <summary>The container's SID. Throws <see cref="Win32Exception"/> when Windows can't create it.</summary>
    public SecurityIdentifier ContainerSid => _sid.Value;

    /// <summary>
    /// The temp folder of a process in this container. Windows points its TEMP and TMP there, over
    /// whatever the parent set, so a child's temporary files land here. Null when Windows has no
    /// folder for the container.
    /// </summary>
    public string? TempFolder()
    {
        if (GetAppContainerFolderPath(ContainerSid.Value, out var path) != 0 || path == IntPtr.Zero)
            return null;
        try
        {
            return Marshal.PtrToStringUni(path) is { Length: > 0 } folder ? Path.Combine(folder, "Temp") : null;
        }
        finally
        {
            Marshal.FreeCoTaskMem(path);
        }
    }

    internal static readonly AsyncLocal<(bool Persistent, Func<DirectorySecurity> Read)?> TestAccess = new();

    // FAT and exFAT don't store access lists. Only skip a grant if the volume says so.
    private static DirectorySecurity? ReadAccess(DirectoryInfo folder)
    {
        var test = TestAccess.Value;
        if (!(test?.Persistent ?? HasPersistentAcls(folder.FullName)))
            return null;

        return test is { } access ? access.Read() : folder.GetAccessControl(AccessControlSections.Access);
    }

    private static bool HasPersistentAcls(string path)
    {
        const uint persistentAcls = 0x8;
        var root = new StringBuilder(Math.Max(261, path.Length + 2));
        if (!GetVolumePathNameW(path, root, (uint)root.Capacity) ||
            !GetVolumeInformationW(root.ToString(), IntPtr.Zero, 0, IntPtr.Zero, IntPtr.Zero, out var flags, IntPtr.Zero, 0))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        return (flags & persistentAcls) != 0;
    }

    /// <summary>
    /// Lets the container use <paramref name="directory"/> and everything in it with
    /// <paramref name="rights"/>, unless its access list already allows that. A folder whose access
    /// list Images may not change (Program Files, say) is left as it is; starting the program then
    /// shows whether the container can reach it.
    /// </summary>
    /// <summary>
    /// True when the container may already use <paramref name="directory"/> with
    /// <paramref name="rights"/>, as it may Program Files, so nothing has to change for it to (V140-374).
    /// </summary>
    public bool CanAlreadyUse(string directory, FileSystemRights rights)
    {
        try
        {
            // A drive without access lists (FAT, exFAT) lets everyone in.
            lock (AclLock)
                return ReadAccess(new DirectoryInfo(directory)) is not { } security || Allows(security, rights);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
        {
            return false;
        }
    }

    /// <returns>False when Windows refused the change, so the container can't use the folder.</returns>
    public bool Allow(string directory, FileSystemRights rights)
    {
        var info = new DirectoryInfo(directory);
        lock (AclLock)
        {
            if (ReadAccess(info) is not { } security)
                return true;
            if (Allows(security, rights))
                return true;

            security.AddAccessRule(new FileSystemAccessRule(
                ContainerSid,
                rights,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            try
            {
                info.SetAccessControl(security);
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// Opens the folder a sandboxed program runs from, <paramref name="programPath"/>'s, with
    /// <paramref name="rights"/> to every application package, this container among them. Only
    /// Images' own files in it are opened (V140-336): those its programs' .deps.json files name,
    /// and the folders it ships, never <paramref name="keepOut"/> or a junction. A portable copy
    /// unpacked among other files, as in Downloads, so opens none of them.
    /// The entries name all application packages, as Program Files does, rather than this
    /// container: Windows refuses a low-integrity program that isn't in a container any file whose
    /// access list names one container, and the Explorer thumbnail decoder and the slide decoder run
    /// from this folder that way (V140-273). The folder itself gets an entry that nothing inherits.
    /// The entries older versions set (every file directly in the folder, every subfolder but
    /// <paramref name="keepOut"/>, and the shared container's) are taken back where they no longer fit.
    /// A folder open to every package by an entry Images didn't set (Program Files) is left as it is.
    /// The folder is the same for every tool, so this takes no container.
    /// </summary>
    /// <exception cref="IOException">The program has no .deps.json, so its own files can't be told apart.</exception>
    public static void AllowProgramFolder(string programPath, string keepOut, FileSystemRights rights)
    {
        var info = new DirectoryInfo(Path.GetDirectoryName(Path.GetFullPath(programPath))!);
        ProgramLayout layout;
        lock (AclLock)
        {
            if (ReadAccess(info) is not { } security)
                return;
            var named = LegacyRules(security);
            var packages = ExplicitRules(security, AllApplicationPackages);
            var filesBelow = packages.Where(rule => IsExactly(rule, rights, InheritanceFlags.ObjectInherit, PropagationFlags.NoPropagateInherit)).ToList();
            var folderOnly = packages.Any(rule =>
                rule.AccessControlType == AccessControlType.Allow &&
                (rule.FileSystemRights & rights) == rights &&
                rule.InheritanceFlags == InheritanceFlags.None);

            // Program Files and System32 are open through entries Images didn't set, and so is
            // everything in them; a subfolder that isn't (System32 has several, whose access lists
            // can't even be read) isn't Images' to open. System32's own entries include a folder-only
            // one shaped like the entry Images sets, beside one everything below inherits, which Images
            // never sets.
            if (named.Count == 0 && filesBelow.Count == 0 && OpenToAllPackages(security, rights) &&
                (!folderOnly || OpenBelowToAllPackages(security, rights)))
                return;

            // Read before anything changes, and only for a folder Images opens itself: System32's
            // programs have no .deps.json, and it needs nothing from Images.
            layout = ProgramLayout.Read(info.FullName, Path.GetFileNameWithoutExtension(programPath));

            if (named.Count > 0 || filesBelow.Count > 0 || !folderOnly)
            {
                // Taking back the entry every file inherited takes it off the files too.
                foreach (var rule in named.Concat(filesBelow))
                    security.RemoveAccessRuleSpecific(rule);
                if (!folderOnly)
                {
                    security.AddAccessRule(new FileSystemAccessRule(
                        AllApplicationPackages,
                        rights,
                        InheritanceFlags.None,
                        PropagationFlags.None,
                        AccessControlType.Allow));
                }

                try
                {
                    info.SetAccessControl(security);
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }

        AllowProgramFiles(info, layout, rights);
        foreach (var folder in info.EnumerateDirectories())
        {
            if (folder.Name.Equals(keepOut, StringComparison.OrdinalIgnoreCase) ||
                (folder.Attributes & FileAttributes.ReparsePoint) != 0)
                continue;
            if (layout.Folders.Contains(folder.Name))
                AllowPackages(folder, rights);
            else
                TakeBackOldFolderEntries(folder, rights);
        }

        TakeBackLegacyEntriesBelow(info, keepOut);
    }

    // The folder's own files are checked again only after something was added to it or taken out of it.
    private static readonly ConcurrentDictionary<string, DateTime> ProgramFilesOpened = new(StringComparer.OrdinalIgnoreCase);

    private static void AllowProgramFiles(DirectoryInfo folder, ProgramLayout layout, FileSystemRights rights)
    {
        folder.Refresh();
        var written = folder.LastWriteTimeUtc;
        if (ProgramFilesOpened.TryGetValue(folder.FullName, out var done) && done == written)
            return;

        foreach (var name in layout.Files)
        {
            var file = new FileInfo(Path.Combine(folder.FullName, name));
            if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                continue;

            lock (AclLock)
            {
                var security = file.GetAccessControl(AccessControlSections.Access);
                if (Grants(security, rights, AllApplicationPackages))
                    continue;

                security.AddAccessRule(new FileSystemAccessRule(AllApplicationPackages, rights, AccessControlType.Allow));
                try
                {
                    file.SetAccessControl(security);
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }

        ProgramFilesOpened[folder.FullName] = written;
    }

    // One subfolder of a program folder: every application package may use it with these rights, and
    // an entry an older Images set there for its shared container, giving no more, is taken back.
    private static void AllowPackages(DirectoryInfo folder, FileSystemRights rights)
    {
        lock (AclLock)
        {
            if (ReadAccess(folder) is not { } security)
                return;
            var changed = false;
            foreach (var rule in LegacyRules(security))
            {
                if (rule.AccessControlType != AccessControlType.Allow ||
                    (rule.FileSystemRights & ~(rights | FileSystemRights.Synchronize)) != 0)
                    continue;
                security.RemoveAccessRuleSpecific(rule);
                changed = true;
            }

            if (!OpenToAllPackages(security, rights))
            {
                security.AddAccessRule(new FileSystemAccessRule(
                    AllApplicationPackages,
                    rights,
                    InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                    PropagationFlags.None,
                    AccessControlType.Allow));
                changed = true;
            }

            if (!changed)
                return;
            try
            {
                folder.SetAccessControl(security);
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    // A subfolder that isn't Images': the entry older versions set on it for every package, and the
    // one for their shared container, are taken back when they match what Images set exactly. One
    // that gives anything more was set by someone else and stays.
    private static void TakeBackOldFolderEntries(DirectoryInfo folder, FileSystemRights rights)
    {
        lock (AclLock)
        {
            if (ReadAccess(folder) is not { } security)
                return;
            var old = ExplicitRules(security, AllApplicationPackages)
                .Where(rule => IsExactly(rule, rights, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None))
                .Concat(LegacyRules(security).Where(rule =>
                    rule.AccessControlType == AccessControlType.Allow &&
                    (rule.FileSystemRights & ~(rights | FileSystemRights.Synchronize)) == 0))
                .ToList();
            if (old.Count == 0)
                return;

            foreach (var rule in old)
                security.RemoveAccessRuleSpecific(rule);
            try
            {
                folder.SetAccessControl(security);
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static bool IsExactly(FileSystemAccessRule rule, FileSystemRights rights, InheritanceFlags inheritance, PropagationFlags propagation)
        => rule.AccessControlType == AccessControlType.Allow &&
           (rule.FileSystemRights & ~FileSystemRights.Synchronize) == rights &&
           rule.InheritanceFlags == inheritance &&
           rule.PropagationFlags == propagation;

    private static List<FileSystemAccessRule> ExplicitRules(FileSystemSecurity security, SecurityIdentifier sid)
        => security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Where(rule => rule.IdentityReference.Equals(sid))
            .ToList();

    // Entries set on the folder itself for the shared container older versions used.
    private static List<FileSystemAccessRule> LegacyRules(FileSystemSecurity security)
        => LegacySid.Value is { } legacy ? ExplicitRules(security, legacy) : [];

    /// <summary>The shared container's SID, for tests that plant the entries older versions set.</summary>
    internal static SecurityIdentifier? LegacyContainerSid => LegacySid.Value;

    // Folders whose whole tree has had the shared container's entries taken off this session.
    private static readonly ConcurrentDictionary<string, byte> LegacySwept = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Takes the entries older versions set for their shared container, which nothing starts in now,
    /// off every folder below <paramref name="root"/> however deep (V140-325), once a session. A
    /// junction isn't followed, and neither is <paramref name="keepOut"/> directly in the root.
    /// </summary>
    internal static void TakeBackLegacyEntriesBelow(DirectoryInfo root, string? keepOut = null)
    {
        if (LegacySid.Value is null || !LegacySwept.TryAdd(root.FullName, 0))
            return;

        var pending = new Stack<DirectoryInfo>();
        Push(root, atRoot: true);
        while (pending.TryPop(out var folder))
        {
            try
            {
                lock (AclLock)
                {
                    if (ReadAccess(folder) is { } security && LegacyRules(security) is { Count: > 0 } legacy)
                    {
                        foreach (var rule in legacy)
                            security.RemoveAccessRuleSpecific(rule);
                        folder.SetAccessControl(security);
                    }
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidOperationException or NotSupportedException)
            {
                // A folder Images may not change keeps the entry; nothing starts in that container.
            }

            Push(folder, atRoot: false);
        }

        void Push(DirectoryInfo parent, bool atRoot)
        {
            try
            {
                foreach (var child in parent.EnumerateDirectories())
                {
                    if ((child.Attributes & FileAttributes.ReparsePoint) != 0 ||
                        (atRoot && keepOut is not null && child.Name.Equals(keepOut, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    pending.Push(child);
                }
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
            {
            }
        }
    }

    /// <summary>
    /// Takes back every entry set on <paramref name="directory"/> itself for the container, and for
    /// the shared container older versions used, whose entries go from every folder below it too.
    /// </summary>
    public void Revoke(string directory)
    {
        var info = new DirectoryInfo(directory);
        TakeBackLegacyEntriesBelow(info);
        lock (AclLock)
        {
            if (ReadAccess(info) is not { } security)
                return;
            var legacy = LegacyRules(security);
            var named = security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .Any(rule => rule.IdentityReference.Equals(ContainerSid));
            if (!named && legacy.Count == 0)
                return;

            security.PurgeAccessRules(ContainerSid);
            foreach (var rule in legacy)
                security.RemoveAccessRuleSpecific(rule);
            try
            {
                info.SetAccessControl(security);
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>Whether an entry for the container, or for every application package, gives the folder itself these rights.</summary>
    internal bool Allows(DirectorySecurity security, FileSystemRights rights)
        => Grants(security, rights, ContainerSid) || OpenToAllPackages(security, rights);

    private static bool OpenToAllPackages(DirectorySecurity security, FileSystemRights rights)
        => Grants(security, rights, AllApplicationPackages);

    // An entry for every application package that the folder's files inherit, as Windows sets on
    // System32 and Program Files ("(OI)(CI)(IO)(GR,GE)"). Images' own entries never inherit past
    // the files directly in the folder.
    private static bool OpenBelowToAllPackages(DirectorySecurity security, FileSystemRights rights)
        => security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Any(rule => rule.AccessControlType == AccessControlType.Allow &&
                         rule.IdentityReference.Equals(AllApplicationPackages) &&
                         (rule.InheritanceFlags & InheritanceFlags.ObjectInherit) != 0 &&
                         (rule.PropagationFlags & PropagationFlags.NoPropagateInherit) == 0 &&
                         (Mapped(rule.FileSystemRights) & rights) == rights);

    // An inherit-only entry keeps the generic rights (GR, GE) it was written with.
    private static FileSystemRights Mapped(FileSystemRights rights)
    {
        const int genericAll = 0x10000000, genericExecute = 0x20000000, genericRead = unchecked((int)0x80000000);
        var bits = (int)rights;
        if ((bits & genericAll) != 0)
            return FileSystemRights.FullControl;
        if ((bits & genericRead) != 0)
            rights |= FileSystemRights.Read | FileSystemRights.Synchronize;
        if ((bits & genericExecute) != 0)
            rights |= FileSystemRights.ExecuteFile | FileSystemRights.ReadAttributes | FileSystemRights.ReadPermissions | FileSystemRights.Synchronize;
        return rights;
    }

    private static bool Grants(FileSystemSecurity security, FileSystemRights rights, SecurityIdentifier sid)
        => security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Any(rule => rule.AccessControlType == AccessControlType.Allow &&
                         (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
                         (rule.FileSystemRights & rights) == rights &&
                         rule.IdentityReference.Equals(sid));

    /// <summary>
    /// Lets the container use this process's window station and desktop, which every program needs
    /// before its first instruction runs (without it, user32 fails to load with 0xC0000142). The
    /// default desktop may already let it in; a desktop another program made usually doesn't. Best
    /// effort: an access list Images may not change is left as it is.
    /// </summary>
    public void AllowCurrentDesktop()
    {
        lock (AclLock)
        {
            AllowWindowObject(GetProcessWindowStation(), WindowStationAccess, OldWindowStationAccess);
            AllowWindowObject(GetThreadDesktop(GetCurrentThreadId()), DesktopAccess);
        }
    }

    // Enumerate, read attributes, use global atoms, read control; not read the screen (V140-356).
    private const int WindowStationAccess = 0x00020123;

    // What older versions gave the container on the window station, read-screen included.
    private const int OldWindowStationAccess = 0x00020323;

    // Read and write objects, create windows and menus, enumerate, read control.
    private const int DesktopAccess = 0x000200C7;

    // An entry for the container that gives exactly takeBack is replaced by one that gives access.
    private void AllowWindowObject(IntPtr handle, int access, int takeBack = 0)
    {
        if (handle == IntPtr.Zero)
            return;
        if (GetSecurityInfo(handle, WindowObject, DaclInformation, IntPtr.Zero, IntPtr.Zero, out _, IntPtr.Zero, out var descriptor) != 0)
            return;

        RawAcl? acl;
        try
        {
            var bytes = new byte[GetSecurityDescriptorLength(descriptor)];
            Marshal.Copy(descriptor, bytes, 0, bytes.Length);
            acl = new RawSecurityDescriptor(bytes, 0).DiscretionaryAcl;
        }
        finally
        {
            LocalFree(descriptor);
        }

        if (acl is null)
            return;

        var tookBack = false;
        for (var i = acl.Count - 1; i >= 0; i--)
        {
            if (takeBack != 0 && acl[i] is CommonAce old &&
                old.AceQualifier == AceQualifier.AccessAllowed &&
                old.AccessMask == takeBack &&
                old.SecurityIdentifier.Equals(ContainerSid))
            {
                acl.RemoveAce(i);
                tookBack = true;
            }
        }

        if (!tookBack && acl.Cast<GenericAce>().OfType<CommonAce>().Any(ace =>
                ace.AceQualifier == AceQualifier.AccessAllowed &&
                (ace.AceFlags & AceFlags.InheritOnly) == 0 &&
                (ace.AccessMask & access) == access &&
                (ace.SecurityIdentifier.Equals(ContainerSid) || ace.SecurityIdentifier.Equals(AllApplicationPackages))))
            return;

        acl.InsertAce(acl.Count, new CommonAce(AceFlags.None, AceQualifier.AccessAllowed, access, ContainerSid, false, null));
        var binary = new byte[acl.BinaryLength];
        acl.GetBinaryForm(binary, 0);
        var native = Marshal.AllocHGlobal(binary.Length);
        try
        {
            Marshal.Copy(binary, 0, native, binary.Length);
            _ = SetSecurityInfo(handle, WindowObject, DaclInformation, IntPtr.Zero, IntPtr.Zero, native, IntPtr.Zero);
        }
        finally
        {
            Marshal.FreeHGlobal(native);
        }
    }

    private const int WindowObject = 7;
    private const int DaclInformation = 4;

    private SecurityIdentifier CreateOrOpen()
    {
        var result = CreateAppContainerProfile(Name, _displayName, _description, IntPtr.Zero, 0, out var sid);
        if (result == AlreadyExists)
            result = DeriveAppContainerSidFromAppContainerName(Name, out sid);
        if (result != 0)
            throw new Win32Exception(result & 0xFFFF);

        try
        {
            return new SecurityIdentifier(sid);
        }
        finally
        {
            FreeSid(sid);
        }
    }

    private static SecurityIdentifier? DeriveSid(string name)
    {
        if (DeriveAppContainerSidFromAppContainerName(name, out var sid) != 0)
            return null;
        try
        {
            return new SecurityIdentifier(sid);
        }
        finally
        {
            FreeSid(sid);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool GetVolumePathNameW(string path, StringBuilder root, uint length);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool GetVolumeInformationW(string root, IntPtr volumeName, uint volumeNameSize,
        IntPtr serialNumber, IntPtr maxComponentLength, out uint flags, IntPtr fileSystemName, uint fileSystemNameSize);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int CreateAppContainerProfile(
        string appContainerName,
        string displayName,
        string description,
        IntPtr capabilities,
        int capabilityCount,
        out IntPtr appContainerSid);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int DeriveAppContainerSidFromAppContainerName(string appContainerName, out IntPtr appContainerSid);

    [DllImport("userenv.dll", CharSet = CharSet.Unicode)]
    private static extern int GetAppContainerFolderPath(string appContainerSid, out IntPtr path);

    [DllImport("advapi32.dll")]
    private static extern IntPtr FreeSid(IntPtr sid);

    [DllImport("advapi32.dll")]
    private static extern int GetSecurityInfo(
        IntPtr handle, int objectType, int securityInfo, IntPtr owner, IntPtr group, out IntPtr dacl, IntPtr sacl, out IntPtr securityDescriptor);

    [DllImport("advapi32.dll")]
    private static extern int SetSecurityInfo(
        IntPtr handle, int objectType, int securityInfo, IntPtr owner, IntPtr group, IntPtr dacl, IntPtr sacl);

    [DllImport("advapi32.dll")]
    private static extern int GetSecurityDescriptorLength(IntPtr securityDescriptor);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);

    [DllImport("user32.dll")]
    private static extern IntPtr GetProcessWindowStation();

    [DllImport("user32.dll")]
    private static extern IntPtr GetThreadDesktop(int threadId);

    [DllImport("kernel32.dll")]
    private static extern int GetCurrentThreadId();
}
