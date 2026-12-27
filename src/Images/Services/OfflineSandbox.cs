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
    /// Lets the container use <paramref name="directory"/> and everything in it with
    /// <paramref name="rights"/>, unless its access list already allows that. A folder whose access
    /// list Images may not change (Program Files, say) is left as it is; starting the program then
    /// shows whether the container can reach it.
    /// </summary>
    public void Allow(string directory, FileSystemRights rights)
    {
        var info = new DirectoryInfo(directory);
        lock (AclLock)
        {
            var security = info.GetAccessControl(AccessControlSections.Access);
            if (Allows(security, rights))
                return;

            security.AddAccessRule(new FileSystemAccessRule(
                ContainerSid,
                rights,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None,
                AccessControlType.Allow));
            try
            {
                info.SetAccessControl(security);
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// Opens a program folder, <paramref name="directory"/>, with <paramref name="rights"/> to every
    /// application package, this container among them, leaving one subfolder, <paramref name="keepOut"/>,
    /// closed. The entries name all application packages, as Program Files does, rather than this
    /// container: Windows refuses a low-integrity program that isn't in a container any file whose
    /// access list names one container, and the Explorer thumbnail decoder and the slide decoder run
    /// from this folder that way (V140-273). The container's access check takes no notice of a deny
    /// entry, so the subfolder stays closed only if nothing above it is opened with inheritance: the
    /// folder itself and the files directly in it are opened, then each other subfolder on its own.
    /// Entries an older Images set for its shared container are taken back, and with them what the
    /// subfolder inherited. The folder is the same for every tool, so this takes no container.
    /// </summary>
    public static void AllowExcept(string directory, string keepOut, FileSystemRights rights)
    {
        var info = new DirectoryInfo(directory);
        lock (AclLock)
        {
            var security = info.GetAccessControl(AccessControlSections.Access);
            var named = LegacyRules(security);
            var filesOnly = ExplicitRules(security, AllApplicationPackages).Any(rule =>
                rule.AccessControlType == AccessControlType.Allow &&
                (rule.FileSystemRights & rights) == rights &&
                rule.InheritanceFlags == InheritanceFlags.ObjectInherit &&
                rule.PropagationFlags == PropagationFlags.NoPropagateInherit);

            // A folder already open through an entry Images didn't set (Program Files, System32) is
            // left as it is, and so is everything in it: what inherits that entry is open already, and
            // a subfolder that doesn't (System32 has several, whose access lists can't even be read)
            // isn't Images' to open.
            if (named.Count == 0 && !filesOnly && OpenToAllPackages(security, rights))
                return;

            if (named.Count > 0 || !filesOnly)
            {
                foreach (var rule in named)
                    security.RemoveAccessRuleSpecific(rule);
                if (!filesOnly)
                {
                    security.AddAccessRule(new FileSystemAccessRule(
                        AllApplicationPackages,
                        rights,
                        InheritanceFlags.ObjectInherit,
                        PropagationFlags.NoPropagateInherit,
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

        foreach (var folder in info.EnumerateDirectories())
        {
            if (!folder.Name.Equals(keepOut, StringComparison.OrdinalIgnoreCase))
                AllowPackages(folder, rights);
        }
    }

    // One subfolder of a program folder: every application package may use it with these rights, and
    // an entry an older Images set there for its shared container, giving no more, is taken back.
    private static void AllowPackages(DirectoryInfo folder, FileSystemRights rights)
    {
        lock (AclLock)
        {
            var security = folder.GetAccessControl(AccessControlSections.Access);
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

    private static List<FileSystemAccessRule> ExplicitRules(DirectorySecurity security, SecurityIdentifier sid)
        => security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Where(rule => rule.IdentityReference.Equals(sid))
            .ToList();

    // Entries set on the folder itself for the shared container older versions used.
    private static List<FileSystemAccessRule> LegacyRules(DirectorySecurity security)
        => LegacySid.Value is { } legacy ? ExplicitRules(security, legacy) : [];

    /// <summary>
    /// Takes back every entry set on <paramref name="directory"/> itself for the container, and for
    /// the shared container older versions used.
    /// </summary>
    public void Revoke(string directory)
    {
        var info = new DirectoryInfo(directory);
        lock (AclLock)
        {
            var security = info.GetAccessControl(AccessControlSections.Access);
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

    private static bool Grants(DirectorySecurity security, FileSystemRights rights, SecurityIdentifier sid)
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
            AllowWindowObject(GetProcessWindowStation(), WindowStationAccess);
            AllowWindowObject(GetThreadDesktop(GetCurrentThreadId()), DesktopAccess);
        }
    }

    // Enumerate, read attributes, use global atoms, read the screen, read control.
    private const int WindowStationAccess = 0x00020323;

    // Read and write objects, create windows and menus, enumerate, read control.
    private const int DesktopAccess = 0x000200C7;

    private void AllowWindowObject(IntPtr handle, int access)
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

        if (acl is null || acl.Cast<GenericAce>().OfType<CommonAce>().Any(ace =>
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
