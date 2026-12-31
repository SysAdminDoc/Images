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

    // V140-335: Scoop's persist makes an empty Data folder before the first start, which mustn't
    // hide data kept in the usual place. V140-373: a copy unpacked inside an older flat one says
    // where that copy's data is.
    [Fact]
    public void PortableMarker_TreatsAnEmptyDataFolderAsNone_AndNamesAnOlderCopysData()
    {
        using var temp = TestDirectory.Create();
        var localAppData = Directory.CreateDirectory(Path.Combine(temp.Path, "local")).FullName;
        var scoop = Directory.CreateDirectory(Path.Combine(temp.Path, "scoop", "0.2.34")).FullName;
        File.WriteAllText(Path.Combine(scoop, AppStorage.PortableMarkerName), "");
        Directory.CreateDirectory(Path.Combine(scoop, "Data"));
        Directory.CreateDirectory(Path.Combine(localAppData, "Images"));
        Assert.Equal(PortableDataState.KeptExistingData, AppStorage.ResolvePortable(scoop, localAppData).State);

        var older = Directory.CreateDirectory(Path.Combine(temp.Path, "Downloads")).FullName;
        File.WriteAllText(Path.Combine(older, AppStorage.PortableMarkerName), "");
        File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(older, "Data")).FullName, "settings.db"), "");
        var nested = Directory.CreateDirectory(Path.Combine(older, "Images-v0.2.34-win-x64")).FullName;
        File.WriteAllText(Path.Combine(nested, AppStorage.PortableMarkerName), "");

        var status = AppStorage.ResolvePortable(nested, Path.Combine(temp.Path, "empty-local"));

        Assert.Equal(PortableDataState.ActiveBesideOlderCopy, status.State);
        Assert.Equal(Path.Combine(nested, "Data"), status.Root);
        Assert.Equal(Path.Combine(older, "Data"), status.OlderCopyData);
        Assert.Contains(Path.Combine(older, "Data"), AboutWindow.DescribeDataFolder(status.State, status.Root!, status.OlderCopyData));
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
