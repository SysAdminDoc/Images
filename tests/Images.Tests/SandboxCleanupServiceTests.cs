using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using Images.Services;

namespace Images.Tests;

public sealed class SandboxCleanupServiceTests
{
    // V140-323: what uninstalling runs. A container of this test's own is made, opened onto a run
    // folder, then removed by name, so the profiles other tests use are left alone.
    [Fact]
    public void RemoveAll_DeletesTheProfilesImagesMade_AndTheFolderAccessTheyHad()
    {
        using var temp = TestDirectory.Create();
        var sandbox = OfflineSandbox.ForPlugin("cleanup" + Guid.NewGuid().ToString("N")[..8]);
        var sid = sandbox.ContainerSid;
        var run = Directory.CreateDirectory(Path.Combine(temp.Path, "runs", "one")).FullName;
        var copy = temp.WriteFile(Path.Combine("runs", "one", "copy.png"), "picture");
        sandbox.Allow(run, FileSystemRights.Modify);
        var file = new FileInfo(copy);
        var fileSecurity = file.GetAccessControl();
        fileSecurity.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.Read, AccessControlType.Allow));
        file.SetAccessControl(fileSecurity);
        Assert.Contains(SandboxCleanupService.ListProfiles(), profile => profile.Sid == sid.Value);

        var result = SandboxCleanupService.RemoveAll(prefix: sandbox.Name, grantRoots: [temp.Path]);

        Assert.Equal(sandbox.Name, Assert.Single(result.Removed), StringComparer.OrdinalIgnoreCase);
        Assert.Empty(result.Failed);
        Assert.DoesNotContain(SandboxCleanupService.ListProfiles(), profile => profile.Sid == sid.Value);
        Assert.Equal(2, result.EntriesTakenBack);
        Assert.False(Names(new DirectoryInfo(run).GetAccessControl(), sid));
        Assert.False(Names(new FileInfo(copy).GetAccessControl(), sid));
    }

    [Fact]
    public void RemoveAll_LeavesProfilesThatArentImages()
    {
        var deleted = new List<string>();

        var result = SandboxCleanupService.RemoveAll(
            grantRoots: [],
            listProfiles: () => [("S-1-15-2-1-2-3-4-5-6-7", "images.sandbox.scripts"), ("S-1-15-2-7-6-5-4-3-2-1", "microsoft.windowscalculator")],
            deleteProfile: name =>
            {
                deleted.Add(name);
                return 0;
            });

        Assert.Equal(["images.sandbox.scripts"], deleted);
        Assert.Equal(["images.sandbox.scripts"], result.Removed);
    }

    private static bool Names(FileSystemSecurity security, SecurityIdentifier sid)
        => security.GetAccessRules(includeExplicit: true, includeInherited: true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>()
            .Any(rule => rule.IdentityReference.Equals(sid));
}
