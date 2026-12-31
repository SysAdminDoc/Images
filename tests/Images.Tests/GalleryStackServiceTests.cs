using System.IO;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class GalleryStackServiceTests
{
    // V140-269: three look-alike shots a second apart stack. A different shot taken with them, and
    // two look-alike pictures with no capture time, stay on their own.
    [Fact]
    public void Build_StacksABurstOfLookAlikePhotos_AndLeavesPicturesWithoutACaptureTimeAlone()
    {
        using var temp = TestDirectory.Create();
        var burst = new[]
        {
            WriteJpeg(temp.Path, "burst-1.jpg", halfDark: false, "2026:12:27 10:00:00"),
            WriteJpeg(temp.Path, "burst-2.jpg", halfDark: false, "2026:12:27 10:00:01"),
            WriteJpeg(temp.Path, "burst-3.jpg", halfDark: false, "2026:12:27 10:00:02"),
        };
        var different = WriteJpeg(temp.Path, "different.jpg", halfDark: true, "2026:12:27 10:00:03");
        var undated = new[]
        {
            WriteJpeg(temp.Path, "undated-1.jpg", halfDark: false, taken: null),
            WriteJpeg(temp.Path, "undated-2.jpg", halfDark: false, taken: null),
        };
        var service = new GalleryStackService(_ => []);

        var stacks = service.Build([.. burst, different, .. undated], CancellationToken.None);

        var stack = Assert.Single(stacks);
        Assert.Equal(burst, stack.Assets.Select(asset => asset.SourcePath).Order(StringComparer.OrdinalIgnoreCase));
        Assert.Contains(stack.Cover.SourcePath, burst);
    }

    // V140-361: a chosen cover that is renamed, alone or with its RAW, keeps its place in the list.
    [Fact]
    public void ChosenCovers_FollowARename_AndKeepTheirPlace()
    {
        using var temp = TestDirectory.Create();
        var settings = new SettingsService(Path.Combine(temp.Path, "settings.db"));
        GalleryStackCovers.Choose(settings, [@"C:\photos\b.jpg"], @"C:\photos\b.jpg");
        GalleryStackCovers.Choose(settings, [@"C:\photos\a.jpg"], @"C:\photos\a.jpg");

        Assert.True(GalleryStackCovers.Rename(settings, [(@"C:\PHOTOS\b.jpg", @"C:\photos\harbor.jpg"), (@"C:\photos\b.cr3", @"C:\photos\harbor.cr3")]));
        Assert.False(GalleryStackCovers.Rename(settings, [(@"C:\photos\c.jpg", @"C:\photos\d.jpg")]));

        var kept = GalleryStackCovers.Read(settings);
        Assert.Equal(0, kept[@"C:\photos\a.jpg"]);
        Assert.Equal(1, kept[@"C:\photos\harbor.jpg"]);
        Assert.False(kept.ContainsKey(@"C:\photos\b.jpg"));
    }

    // V140-314: the photos picked to stand for stacks are bounded. A new choice goes first, the oldest
    // falls off, and picking a stack's photo replaces whatever was chosen among its photos before.
    [Fact]
    public void ChosenCovers_KeepTheNewestUpToTheBound_OneChoicePerStack()
    {
        using var temp = TestDirectory.Create();
        var settings = new SettingsService(Path.Combine(temp.Path, "settings.db"));
        var full = Enumerable.Range(0, GalleryStackCovers.MaxChoices).Select(index => $@"C:\photos\IMG_{index:D5}.jpg").ToArray();
        settings.SetString(Keys.GalleryStackCovers, System.Text.Json.JsonSerializer.Serialize(full));

        GalleryStackCovers.Choose(settings, [@"C:\photos\new-1.jpg", @"C:\photos\IMG_00005.jpg"], @"C:\photos\new-1.jpg");

        var kept = GalleryStackCovers.Read(settings);
        Assert.Equal(GalleryStackCovers.MaxChoices, kept.Count);
        Assert.Equal(0, kept[@"C:\PHOTOS\new-1.jpg"]);
        Assert.False(kept.ContainsKey(@"C:\photos\IMG_00005.jpg"));
        Assert.True(kept.ContainsKey(full[^1]));

        GalleryStackCovers.Choose(settings, [@"C:\photos\new-2.jpg"], @"C:\photos\new-2.jpg");

        kept = GalleryStackCovers.Read(settings);
        Assert.Equal(GalleryStackCovers.MaxChoices, kept.Count);
        Assert.Equal(0, kept[@"C:\photos\new-2.jpg"]);
        Assert.Equal(1, kept[@"C:\photos\new-1.jpg"]);
        Assert.False(kept.ContainsKey(full[^1]));
    }

    // A huge folder is never one long run of decodes: photos the catalog knows aren't read, and the
    // rest are read up to the bound.
    [Fact]
    public void Build_ReadsNoMoreThanTheBound_AndTakesWhatTheCatalogKnows()
    {
        using var temp = TestDirectory.Create();
        var paths = Enumerable.Range(0, GalleryStackService.MaxReadPerBuild + 5)
            .Select(index =>
            {
                var path = Path.Combine(temp.Path, $"photo-{index:D5}.jpg");
                File.WriteAllBytes(path, [1, 2, 3]);
                return path;
            })
            .ToArray();
        var catalogued = paths.Take(3)
            .Select(path => new CatalogAssetRecord(
                path, path, 3, DateTimeOffset.UtcNow, new DateTimeOffset(File.GetLastWriteTimeUtc(path)),
                40, 30, "JPG", "JPEG", null, [], null, null, DateTimeOffset.UtcNow, PerceptualHash: 7UL))
            .ToArray();
        var reads = new List<string>();
        var service = new GalleryStackService(
            folder => string.Equals(folder, temp.Path, StringComparison.OrdinalIgnoreCase) ? catalogued : [],
            (path, _) =>
            {
                reads.Add(path);
                return null;
            });

        service.Build(paths, CancellationToken.None);

        Assert.Equal(GalleryStackService.MaxReadPerBuild, reads.Count);
        Assert.DoesNotContain(reads, path => catalogued.Any(record => record.SourcePath == path));
    }

    private static string WriteJpeg(string folder, string name, bool halfDark, string? taken)
    {
        const uint size = 32;
        var pixels = new byte[size * size * 3];
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var value = halfDark && x < size / 2 ? (byte)20 : (byte)200;
                var offset = (int)((y * size + x) * 3);
                pixels[offset] = value;
                pixels[offset + 1] = value;
                pixels[offset + 2] = value;
            }
        }

        var path = Path.Combine(folder, name);
        using var image = new MagickImage(pixels, new PixelReadSettings(size, size, StorageType.Char, PixelMapping.RGB));
        image.Format = MagickFormat.Jpeg;
        if (taken is not null)
        {
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.DateTimeOriginal, taken);
            image.SetProfile(exif);
        }

        image.Write(path);
        return path;
    }
}
