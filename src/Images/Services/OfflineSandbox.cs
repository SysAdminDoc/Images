using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Images.Services;

/// <summary>
/// The AppContainer that plugin and script hosts run in (V140-107). It holds no capabilities, so
/// Windows refuses every network connection made from inside it, loopback included, and the
/// program reaches only what names the container or all application packages in its access list:
/// the Windows and Program Files folders, plus the folders <see cref="Allow"/> opens to it.
/// Creating the container is a per-user operation and needs no administrator rights.
/// </summary>
internal static class OfflineSandbox
{
    internal const string ContainerName = "Images.OfflineSandbox";
    private const int AlreadyExists = unchecked((int)0x800700B7);
    private static readonly SecurityIdentifier AllApplicationPackages = new("S-1-15-2-1");
    private static readonly Lazy<SecurityIdentifier> Sid = new(CreateOrOpen, LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly object AclLock = new();

    /// <summary>The container's SID. Throws <see cref="Win32Exception"/> when Windows can't create it.</summary>
    public static SecurityIdentifier ContainerSid => Sid.Value;

    /// <summary>
    /// Lets the container use <paramref name="directory"/> and everything in it with
    /// <paramref name="rights"/>, unless its access list already allows that. A folder whose access
    /// list Images may not change (Program Files, say) is left as it is; starting the program then
    /// shows whether the container can reach it.
    /// </summary>
    public static void Allow(string directory, FileSystemRights rights)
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
    /// <see cref="Allow"/> for <paramref name="directory"/> with one subfolder, <paramref name="keepOut"/>,
    /// left out. The container's access check takes no notice of a deny entry for it, so a subfolder
    /// stays closed only if nothing above it is opened with inheritance: the folder itself and the
    /// files directly in it are opened, then each other subfolder on its own. An entry an older
    /// Images set on the whole folder is taken back first, and with it what the subfolder inherited.
    /// </summary>
    public static void AllowExcept(string directory, string keepOut, FileSystemRights rights)
    {
        var info = new DirectoryInfo(directory);
        lock (AclLock)
        {
            var security = info.GetAccessControl(AccessControlSections.Access);
            var own = security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .Where(rule => rule.IdentityReference.Equals(ContainerSid))
                .ToList();
            var filesOnly = own.Any(rule => rule.AccessControlType == AccessControlType.Allow &&
                                            (rule.FileSystemRights & rights) == rights &&
                                            rule.InheritanceFlags == InheritanceFlags.ObjectInherit &&
                                            rule.PropagationFlags == PropagationFlags.NoPropagateInherit);
            var whole = own.Any(rule => (rule.InheritanceFlags & InheritanceFlags.ContainerInherit) != 0);

            // A folder already open through an entry Images didn't set (Program Files) is left as it is.
            if ((!filesOnly || whole) && !(own.Count == 0 && Allows(security, rights)))
            {
                security.PurgeAccessRules(ContainerSid);
                security.AddAccessRule(new FileSystemAccessRule(
                    ContainerSid,
                    rights,
                    InheritanceFlags.ObjectInherit,
                    PropagationFlags.NoPropagateInherit,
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

        foreach (var folder in info.EnumerateDirectories())
        {
            if (!folder.Name.Equals(keepOut, StringComparison.OrdinalIgnoreCase))
                Allow(folder.FullName, rights);
        }
    }

    /// <summary>Takes back every entry for the container set on <paramref name="directory"/> itself.</summary>
    public static void Revoke(string directory)
    {
        var info = new DirectoryInfo(directory);
        lock (AclLock)
        {
            var security = info.GetAccessControl(AccessControlSections.Access);
            var named = security.GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier))
                .Cast<FileSystemAccessRule>()
                .Any(rule => rule.IdentityReference.Equals(ContainerSid));
            if (!named)
                return;

            security.PurgeAccessRules(ContainerSid);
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
    internal static bool Allows(DirectorySecurity security, FileSystemRights rights)
        => security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Any(rule => rule.AccessControlType == AccessControlType.Allow &&
                         (rule.PropagationFlags & PropagationFlags.InheritOnly) == 0 &&
                         (rule.FileSystemRights & rights) == rights &&
                         (rule.IdentityReference.Equals(ContainerSid) || rule.IdentityReference.Equals(AllApplicationPackages)));

    /// <summary>
    /// Lets the container use this process's window station and desktop, which every program needs
    /// before its first instruction runs (without it, user32 fails to load with 0xC0000142). The
    /// default desktop may already let it in; a desktop another program made usually doesn't. Best
    /// effort: an access list Images may not change is left as it is.
    /// </summary>
    public static void AllowCurrentDesktop()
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

    private static void AllowWindowObject(IntPtr handle, int access)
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

    private static SecurityIdentifier CreateOrOpen()
    {
        var result = CreateAppContainerProfile(
            ContainerName,
            "Images offline sandbox",
            "Runs the Images plugins and scripts you turn on, without network access.",
            IntPtr.Zero,
            0,
            out var sid);
        if (result == AlreadyExists)
            result = DeriveAppContainerSidFromAppContainerName(ContainerName, out sid);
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
