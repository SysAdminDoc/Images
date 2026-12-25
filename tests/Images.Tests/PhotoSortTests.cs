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
}
