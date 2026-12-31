using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class AtomicFileReplaceTests
{
    private static readonly DateTime Created = new(2020, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    private static readonly SecurityIdentifier Everyone = new(WellKnownSidType.WorldSid, null);

    [Theory]
    [InlineData("export")]
    [InlineData("jpeg-metadata")]
    [InlineData("sidecar-location")]
    [InlineData("sidecar-edit-stack")]
    [InlineData("sidecar-regions")]
    public void EveryWrite_KeepsTheFilesCreationTimePermissionsAndStreams(string writer)
    {
        using var temp = TestDirectory.Create();
        var (target, write) = Prepare(temp.Path, writer);
        Mark(target);

        write();

        // Written anew, not left alone.
        Assert.NotEqual(Created, File.GetLastWriteTimeUtc(target));
        AssertMarked(target);
    }

    [Fact]
    public void Replace_WhenTheReplaceStopsAfterMovingTheTargetAside_PutsTheOriginalBack()
    {
        using var temp = TestDirectory.Create();
        var target = temp.WriteFile("photo.jpg", "old");
        var source = temp.WriteFile("new.tmp", "new");

        // ReplaceFileW error 1177: the original already sits under the backup name.
        var error = Assert.Throws<IOException>(() => AtomicFileReplace.Replace(source, target, (_, replaced, backup) =>
        {
            File.Move(replaced, backup);
            throw new IOException("Unable to move the replacement file.", unchecked((int)0x80070499));
        }));

        Assert.Equal(unchecked((int)0x80070499), error.HResult);
        Assert.Equal("old", File.ReadAllText(target));
        Assert.Empty(Directory.GetFiles(temp.Path, "*.bak"));
    }

    [Fact]
    public void Replace_FromAnotherDrive_KeepsTheTargetsDetailsToo()
    {
        using var near = TestDirectory.CreateOnDriveOf(AppContext.BaseDirectory);
        using var far = TestDirectory.Create();
        Assert.SkipWhen(OnOneDrive(near.Path, far.Path), "The tests and the temporary folder are on the same drive here.");
        var target = near.WriteFile("photo.jpg", "old");
        var source = far.WriteFile("new.tmp", "new");
        Mark(target);

        AtomicFileReplace.Replace(source, target);

        Assert.Equal("new", File.ReadAllText(target));
        Assert.False(File.Exists(source));
        AssertMarked(target);
        Assert.Equal(["photo.jpg"], Directory.GetFiles(near.Path).Select(Path.GetFileName).ToArray());
    }

    [Fact]
    public void Replace_WhenNothingIsThereYet_MovesTheFileIn()
    {
        using var temp = TestDirectory.Create();
        var source = temp.WriteFile("new.tmp", "new");
        var target = Path.Combine(temp.Path, "photo.jpg");

        AtomicFileReplace.Replace(source, target);

        Assert.Equal("new", File.ReadAllText(target));
        Assert.False(File.Exists(source));
    }

    [Fact]
    public void RestoringABackupKeptOnAnotherDrive_PutsTheOriginalBack()
    {
        using var photos = TestDirectory.CreateOnDriveOf(AppContext.BaseDirectory);
        using var storage = TestDirectory.Create();
        var photo = photos.WriteFile("photo.jpg", "edited");
        var backup = storage.WriteFile("backup.jpg", "original");
        Mark(photo);
        var recovery = new RecoveryCenterService(() => Path.Combine(storage.Path, "recovery"));
        var record = recovery.RecordWriteback(photo, "Rotate", "Turned it", backup);

        Assert.Equal(RecoveryRestoreStatus.Restored, recovery.Restore(record.Id).Status);

        Assert.Equal("original", File.ReadAllText(photo));
        AssertMarked(photo);
    }

    private static (string Target, Action Write) Prepare(string folder, string writer)
    {
        switch (writer)
        {
            case "export":
            {
                var target = Path.Combine(folder, "export.png");
                File.WriteAllBytes(target, [1, 2, 3]);
                return (target, () => ImageExportService.WriteAtomically(target, stream => stream.Write([4, 5, 6])));
            }

            case "jpeg-metadata":
            {
                var target = Path.Combine(folder, "photo.jpg");
                using (var image = ExportEncoderServiceTests.SolidImage(16, 16, 0x20, 0x40, 0x60))
                    image.Write(target, MagickFormat.Jpeg);
                return (target, () => JpegMetadataSegments.Refresh(target, 16, 16, turnedUpright: false));
            }

            case "sidecar-location":
            {
                var target = Path.Combine(folder, "photo.jpg.xmp");
                File.WriteAllText(target, """
                    <x:xmpmeta xmlns:x="adobe:ns:meta/">
                      <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
                        <rdf:Description rdf:about="" xmlns:exif="http://ns.adobe.com/exif/1.0/">
                          <exif:GPSLatitude>51,30.0N</exif:GPSLatitude>
                        </rdf:Description>
                      </rdf:RDF>
                    </x:xmpmeta>
                    """);
                return (target, () => MetadataEditService.StripSidecarLocation(target));
            }

            case "sidecar-edit-stack":
            {
                var image = Path.Combine(folder, "photo.png");
                using (var picture = ExportEncoderServiceTests.SolidImage(8, 8, 0x20, 0x40, 0x60))
                    picture.Write(image, MagickFormat.Png);
                var edits = new NonDestructiveEditService();
                Assert.True(edits.AppendOperation(image, "flip-horizontal").Success);
                return (image + ".xmp", () => Assert.True(edits.AppendOperation(image, "flip-vertical").Success));
            }

            case "sidecar-regions":
            {
                var image = Path.Combine(folder, "family.jpg");
                File.WriteAllText(image + ".xmp", RegionMapTests.Packet);
                var map = RegionMap.Start(400, 200);
                map.Rotate(90, 200, 400);
                return (image + ".xmp", () => XmpRegions.MoveInSidecar(image, map, sourceOrientation: 1));
            }

            default:
                throw new ArgumentOutOfRangeException(nameof(writer), writer, null);
        }
    }

    private static bool OnOneDrive(string first, string second)
        => string.Equals(Path.GetPathRoot(first), Path.GetPathRoot(second), StringComparison.OrdinalIgnoreCase);

    // What a plain move over the file loses: an alternate data stream (the Mark of the Web is one),
    // a permission set on the file itself, and the date it was created.
    private static void Mark(string path)
    {
        File.WriteAllText(path + ":test", "kept");
        var file = new FileInfo(path);
        var security = file.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(Everyone, FileSystemRights.ReadData, AccessControlType.Allow));
        file.SetAccessControl(security);
        File.SetCreationTimeUtc(path, Created);
        File.SetLastWriteTimeUtc(path, Created);
    }

    private static void AssertMarked(string path)
    {
        Assert.Equal("kept", File.ReadAllText(path + ":test"));
        Assert.Equal(Created, File.GetCreationTimeUtc(path));
        var rules = new FileInfo(path).GetAccessControl().GetAccessRules(includeExplicit: true, includeInherited: false, typeof(SecurityIdentifier));
        Assert.Contains(rules.OfType<FileSystemAccessRule>(), rule => rule.IdentityReference == Everyone && rule.AccessControlType == AccessControlType.Allow);
    }
}
