using System.IO;
using Images.Services;

namespace Images.Tests;

public sealed class ImageFileTransferServiceTests
{
    [Fact]
    public void Copy_ResolvesNameCollisionAndCopiesMatchingSidecars()
    {
        using var temp = TestDirectory.Create();
        var sourceFolder = Path.Combine(temp.Path, "source");
        var destinationFolder = Path.Combine(temp.Path, "destination");
        Directory.CreateDirectory(sourceFolder);
        Directory.CreateDirectory(destinationFolder);

        var source = Path.Combine(sourceFolder, "photo.jpg");
        File.WriteAllText(source, "image");
        File.WriteAllText(source + ".xmp", "primary-sidecar");
        File.WriteAllText(Path.Combine(sourceFolder, "photo.xmp"), "stem-sidecar");
        File.WriteAllText(Path.Combine(destinationFolder, "photo.jpg"), "existing");

        var result = new ImageFileTransferService().Transfer(source, destinationFolder, ImageFileTransferMode.Copy);

        var expectedImage = Path.Combine(destinationFolder, "photo (2).jpg");
        Assert.Equal(ImageFileTransferStatus.Succeeded, result.Status);
        Assert.Equal(expectedImage, result.DestinationPath);
        Assert.True(File.Exists(source));
        Assert.Equal("image", File.ReadAllText(expectedImage));
        Assert.Equal("primary-sidecar", File.ReadAllText(expectedImage + ".xmp"));
        Assert.Equal("stem-sidecar", File.ReadAllText(Path.Combine(destinationFolder, "photo (2).xmp")));
        Assert.Equal(
            [expectedImage + ".xmp", Path.Combine(destinationFolder, "photo (2).xmp")],
            result.SidecarDestinationPaths);
    }

    [Fact]
    public void Move_MovesImageAndMatchingSidecars()
    {
        using var temp = TestDirectory.Create();
        var sourceFolder = Path.Combine(temp.Path, "source");
        var destinationFolder = Path.Combine(temp.Path, "destination");
        Directory.CreateDirectory(sourceFolder);
        Directory.CreateDirectory(destinationFolder);

        var source = Path.Combine(sourceFolder, "scan.png");
        var sourcePrimarySidecar = source + ".xmp";
        File.WriteAllText(source, "image");
        File.WriteAllText(sourcePrimarySidecar, "primary-sidecar");

        var result = new ImageFileTransferService().Transfer(source, destinationFolder, ImageFileTransferMode.Move);

        var expectedImage = Path.Combine(destinationFolder, "scan.png");
        Assert.Equal(ImageFileTransferStatus.Succeeded, result.Status);
        Assert.Equal(expectedImage, result.DestinationPath);
        Assert.False(File.Exists(source));
        Assert.False(File.Exists(sourcePrimarySidecar));
        Assert.Equal("image", File.ReadAllText(expectedImage));
        Assert.Equal("primary-sidecar", File.ReadAllText(expectedImage + ".xmp"));
    }

    // Between drives a move is a copy and a delete, and Windows can report success when the delete
    // fails. Needs a folder on another volume, so it runs only when one is named.
    [Fact]
    public void Move_ToAnotherDrive_WhenTheOriginalCantBeDeleted_KeepsItAndSaysTheMoveFailed()
    {
        var otherDrive = Environment.GetEnvironmentVariable("IMAGES_TEST_OTHER_DRIVE");
        if (string.IsNullOrWhiteSpace(otherDrive) || !Directory.Exists(otherDrive))
            Assert.Skip("Set IMAGES_TEST_OTHER_DRIVE to a folder on another volume to run the cross-drive move.");

        using var temp = TestDirectory.Create();
        var destinationFolder = Directory.CreateDirectory(Path.Combine(otherDrive, "images-move-" + Guid.NewGuid().ToString("N"))).FullName;
        try
        {
            Assert.NotEqual(Path.GetPathRoot(temp.Path), Path.GetPathRoot(destinationFolder), StringComparer.OrdinalIgnoreCase);
            var source = Path.Combine(temp.Path, "scan.png");
            File.WriteAllText(source, "image");

            ImageFileTransferResult result;
            using (new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
                result = new ImageFileTransferService().Transfer(source, destinationFolder, ImageFileTransferMode.Move);

            Assert.False(result.Success);
            Assert.Equal("image", File.ReadAllText(source));
            Assert.Empty(Directory.EnumerateFileSystemEntries(destinationFolder));
        }
        finally
        {
            Directory.Delete(destinationFolder, recursive: true);
        }
    }

    [Fact]
    public void Move_ToCurrentFolderReturnsAlreadyInDestination()
    {
        using var temp = TestDirectory.Create();
        var source = Path.Combine(temp.Path, "scan.png");
        File.WriteAllText(source, "image");

        var result = new ImageFileTransferService().Transfer(source, temp.Path, ImageFileTransferMode.Move);

        Assert.Equal(ImageFileTransferStatus.AlreadyInDestination, result.Status);
        Assert.True(File.Exists(source));
    }

    [Fact]
    public void Transfer_WhenDestinationFolderIsMissingReturnsDestinationMissing()
    {
        using var temp = TestDirectory.Create();
        var source = Path.Combine(temp.Path, "scan.png");
        File.WriteAllText(source, "image");

        var result = new ImageFileTransferService().Transfer(
            source,
            Path.Combine(temp.Path, "missing"),
            ImageFileTransferMode.Copy);

        Assert.Equal(ImageFileTransferStatus.DestinationMissing, result.Status);
        Assert.True(File.Exists(source));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("CR3", false)]
    [InlineData("JPG", true)]
    public void Move_JpegShotWithARawFile_TakesTheSharedSidecarOnlyWhenItNamesTheJpeg(string? namedExtension, bool expectedToMove)
    {
        using var temp = TestDirectory.Create();
        var destination = Directory.CreateDirectory(Path.Combine(temp.Path, "out")).FullName;
        var jpeg = temp.WriteFile("IMG_1.jpg", "jpeg");
        temp.WriteFile("IMG_1.CR3", "raw");
        var named = namedExtension is null ? "" : $" photoshop:SidecarForExtension=\"{namedExtension}\"";
        var sidecar = temp.WriteFile("IMG_1.xmp", $"""
            <x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#"><rdf:Description xmlns:photoshop="http://ns.adobe.com/photoshop/1.0/"{named}/></rdf:RDF></x:xmpmeta>
            """);

        var result = new ImageFileTransferService().Transfer(jpeg, destination, ImageFileTransferMode.Move);

        Assert.Equal(ImageFileTransferStatus.Succeeded, result.Status);
        Assert.Equal(!expectedToMove, File.Exists(sidecar));
        Assert.Equal(expectedToMove, File.Exists(Path.Combine(destination, "IMG_1.xmp")));
    }
}
