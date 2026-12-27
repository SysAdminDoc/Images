using System.Globalization;
using System.IO;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class PhotoSortTests
{
    [Fact]
    public void TakenAndDimensionSorts_UseTheFactsOnceRead_FileDateBeforeThat_AndNeverReadAnOnlineOnlyFile()
    {
        using var temp = TestDirectory.Create();
        // Names, modified dates and capture dates all disagree, so each sort shows which one it used.
        var a = Photo(temp.Path, "a.jpg", new DateTime(2024, 3, 1, 9, 0, 0), 300, 100, modified: new DateTime(2025, 1, 3));
        var b = Photo(temp.Path, "b.jpg", new DateTime(2019, 7, 4, 12, 0, 0), 120, 400, modified: new DateTime(2025, 1, 1));
        var c = Photo(temp.Path, "c.jpg", null, 250, 250, modified: new DateTime(2021, 6, 1));
        var cloud = Photo(temp.Path, "d.jpg", new DateTime(2010, 1, 1), 900, 900, modified: new DateTime(2025, 1, 2));
        List<string> files = [a, b, c, cloud];

        List<string> Sorted(DirectorySortMode mode)
        {
            var list = files.ToList();
            DirectoryNavigator.Sort(list, mode);
            return list;
        }

        // Nothing read yet: the modified dates stand in, and every size is unknown.
        Assert.Equal([a, cloud, b, c], Sorted(DirectorySortMode.TakenNewest));

        using (CloudFileState.Pretend(cloud, FileAttributes.Archive | CloudFileState.RecallOnDataAccess))
            Assert.Equal(3, PhotoSortFacts.Fill(files));
        Assert.True(PhotoSortFacts.IsMissing(cloud));

        Assert.Equal([cloud, a, c, b], Sorted(DirectorySortMode.TakenNewest));
        Assert.Equal([b, c, a, cloud], Sorted(DirectorySortMode.TakenOldest));
        Assert.Equal([a, c, b, cloud], Sorted(DirectorySortMode.WidthLargest));
        Assert.Equal([b, c, a, cloud], Sorted(DirectorySortMode.HeightLargest));
        Assert.Equal([c, b, a, cloud], Sorted(DirectorySortMode.MegapixelsLargest));
    }

    // V140-265: Explorer's Date column (System.ItemDate) is a photo's capture date, and for a file
    // without one, such as a screenshot, the earlier of its created and modified dates. Its Date
    // taken column dates the camera files the same way. Following either must page in that order.
    [Fact]
    public void ExplorersDateAndDateTakenSorts_PageCameraFilesAndScreenshotsInExplorersOrder()
    {
        using var temp = TestDirectory.Create();
        var first = Photo(temp.Path, "DSC_0001.jpg", new DateTime(2024, 5, 1, 10, 0, 0), 64, 48, modified: new DateTime(2025, 2, 1));
        var third = Photo(temp.Path, "DSC_0002.jpg", new DateTime(2024, 5, 3, 10, 0, 0), 64, 48, modified: new DateTime(2025, 2, 1));
        // Taken on 2 May and cropped a year later: Explorer dates it by its creation.
        var second = Screenshot(temp.Path, "Capture A.png", created: new DateTime(2024, 5, 2, 9, 0, 0), modified: new DateTime(2025, 6, 1));
        // Copied onto this disk in June 2025 but last changed on 4 May 2024: dated by the change.
        var fourth = Screenshot(temp.Path, "Capture B.png", created: new DateTime(2025, 6, 1), modified: new DateTime(2024, 5, 4, 9, 0, 0));
        List<string> files = [fourth, second, third, first];
        PhotoSortFacts.Fill(files);

        List<string> Sorted(ShellPropertyKey column, bool ascending)
        {
            var mode = ExplorerViewOrderService.Map(column, ascending, default, true);
            Assert.NotNull(mode);
            var list = files.ToList();
            DirectoryNavigator.Sort(list, mode.Value);
            return list;
        }

        Assert.Equal([first, second, third, fourth], Sorted(ExplorerViewOrderService.ItemDate, ascending: true));
        Assert.Equal([fourth, third, second, first], Sorted(ExplorerViewOrderService.ItemDate, ascending: false));
        Assert.Equal([first, third], Sorted(ExplorerViewOrderService.DateTaken, ascending: true).Where(file => file.EndsWith(".jpg", StringComparison.Ordinal)).ToList());
        Assert.Equal([third, first], Sorted(ExplorerViewOrderService.DateTaken, ascending: false).Where(file => file.EndsWith(".jpg", StringComparison.Ordinal)).ToList());
    }

    [Fact]
    public void Random_StaysPutWhileTheFolderIsOpen_AndPickingItAgainReshuffles()
    {
        using var temp = TestDirectory.Create();
        for (var i = 0; i < 40; i++)
            File.WriteAllBytes(Path.Combine(temp.Path, $"IMG_{i:000}.jpg"), [0xFF, 0xD8, 0xFF, 0xD9]);
        using var navigator = new DirectoryNavigator();
        Assert.True(navigator.Open(Path.Combine(temp.Path, "IMG_000.jpg")));
        var byName = navigator.Files.ToList();

        Assert.True(navigator.SetSortMode(DirectorySortMode.Random));
        var dealt = navigator.Files.ToList();
        Assert.NotEqual(byName, dealt);
        Assert.Equal(byName.Order(StringComparer.OrdinalIgnoreCase), dealt.Order(StringComparer.OrdinalIgnoreCase));

        Assert.True(navigator.SetSortMode(DirectorySortMode.Random));
        Assert.NotEqual(dealt, navigator.Files);

        var reshuffled = navigator.Files.ToList();
        Assert.True(navigator.Open(Path.Combine(temp.Path, "IMG_005.jpg")));
        Assert.Equal(reshuffled, navigator.Files);
        Assert.Equal(Path.Combine(temp.Path, "IMG_005.jpg"), navigator.CurrentPath);
    }

    private static string Photo(string folder, string name, DateTime? taken, uint width, uint height, DateTime modified)
    {
        var path = Path.Combine(folder, name);
        using (var image = new MagickImage(MagickColors.SlateGray, width, height))
        {
            if (taken is { } date)
            {
                var exif = new ExifProfile();
                exif.SetValue(ExifTag.DateTimeOriginal, date.ToString("yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture));
                image.SetProfile(exif);
            }

            image.Write(path, MagickFormat.Jpeg);
        }

        File.SetLastWriteTime(path, modified);
        return path;
    }

    // A PNG with no EXIF, as Windows' screenshot tools save it, built from raw pixels.
    private static string Screenshot(string folder, string name, DateTime created, DateTime modified)
    {
        var path = Path.Combine(folder, name);
        using (var image = ExportEncoderServiceTests.SolidImage(32, 24))
            image.Write(path, MagickFormat.Png);
        File.SetCreationTime(path, created);
        File.SetLastWriteTime(path, modified);
        return path;
    }
}
