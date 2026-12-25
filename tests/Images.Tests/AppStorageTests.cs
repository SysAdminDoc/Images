using System.IO;
using Images.Services;

namespace Images.Tests;

public sealed class AppStorageTests
{
    [Fact]
    public void TryGetAppDirectoryForRoots_WhenFirstRootFails_FallsBackToNextRoot()
    {
        using var temp = TestDirectory.Create();

        var path = AppStorage.TryGetAppDirectoryForRoots(["\0invalid", temp.Path], "thumbs");

        Assert.Equal(Path.Combine(temp.Path, "Images", "thumbs"), path);
        Assert.True(Directory.Exists(path));
    }

    // V140-167: a portable.txt beside the exe moves the data into a Data folder there, unless the
    // folder can't be written or this copy already kept its data in the usual place.
    [Fact]
    public void PortableMarker_PicksTheDataFolderBesideTheExe_OrSaysWhyNot()
    {
        using var temp = TestDirectory.Create();
        var app = Directory.CreateDirectory(Path.Combine(temp.Path, "app")).FullName;
        var localAppData = Directory.CreateDirectory(Path.Combine(temp.Path, "local")).FullName;

        Assert.Equal(PortableDataState.Off, AppStorage.ResolvePortable(app, localAppData).State);

        File.WriteAllText(Path.Combine(app, AppStorage.PortableMarkerName), "");
        var portable = AppStorage.ResolvePortable(app, localAppData);
        Assert.Equal(PortableDataState.Active, portable.State);
        Assert.Equal(Path.Combine(app, "Data"), portable.Root);
        Assert.True(Directory.Exists(portable.Root));
        Assert.False(Directory.Exists(Path.Combine(localAppData, "Images")));

        // An older copy's data in the usual place keeps being used until the user moves it.
        var unzippedOver = Directory.CreateDirectory(Path.Combine(temp.Path, "unzipped-over")).FullName;
        File.WriteAllText(Path.Combine(unzippedOver, AppStorage.PortableMarkerName), "");
        Directory.CreateDirectory(Path.Combine(localAppData, "Images"));
        Assert.Equal(PortableDataState.KeptExistingData, AppStorage.ResolvePortable(unzippedOver, localAppData).State);

        // A Data "folder" that is really a file stands in for a folder that can't be written.
        var readOnly = Directory.CreateDirectory(Path.Combine(temp.Path, "read-only")).FullName;
        File.WriteAllText(Path.Combine(readOnly, AppStorage.PortableMarkerName), "");
        File.WriteAllText(Path.Combine(readOnly, "Data"), "not a folder");
        var refused = AppStorage.ResolvePortable(readOnly, Path.Combine(temp.Path, "empty-local"));
        Assert.Equal(PortableDataState.FolderNotWritable, refused.State);
        Assert.Null(refused.Root);
        Assert.Contains("can't be written", AboutWindow.DescribeDataFolder(refused.State, @"C:\Users\x\AppData\Local\Images"));
    }

    [Fact]
    public void TryGetAppDirectoryForRoots_WhenAllRootsFail_ReturnsNull()
    {
        var path = AppStorage.TryGetAppDirectoryForRoots(["\0invalid"], "thumbs");

        Assert.Null(path);
    }

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("thumbs\\nested")]
    [InlineData("thumbs/nested")]
    public void TryGetAppDirectoryForRoots_WhenSegmentCanEscapeImagesRoot_ReturnsNull(string segment)
    {
        using var temp = TestDirectory.Create();

        var path = AppStorage.TryGetAppDirectoryForRoots([temp.Path], segment);

        Assert.Null(path);
        Assert.False(Directory.Exists(Path.Combine(temp.Path, "Images")));
    }
}
