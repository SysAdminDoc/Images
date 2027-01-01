using System.IO;
using Images.Localization;
using Images.Services;

namespace Images.Tests;

// V140-350: every writer's leftovers go after a crash, not only a rotate's, and so do the work
// copies under %TEMP%\Images. Anything under an hour old may belong to a save still running.
public sealed class LeftoverTidyServiceTests
{
    [Fact]
    public void CleanFolder_DeletesOldWriterTemps_OffersAReplaceBackup_AndKeepsYoungOnes()
    {
        using var temp = TestDirectory.Create();
        var recovery = new RecoveryCenterService(getStorageRoot: () => Directory.CreateDirectory(Path.Combine(temp.Path, "recovery")).FullName);
        var folder = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
        var photo = temp.WriteFile("photos/photo.jpg", "picture");
        var repack = Aged(Path.Combine(folder, $".images-repack-{Guid.NewGuid():N}.jpg.tmp"), hours: 2);
        var metadata = Aged(Path.Combine(folder, $".images-{Guid.NewGuid():N}.jpg.tmp"), hours: 2);
        var sidecar = Aged(Path.Combine(folder, $"photo.jpg.xmp.{Guid.NewGuid():N}.images-tmp"), hours: 2);
        var backup = Aged(Path.Combine(folder, $".images-replace-{Guid.NewGuid():N}.jpg.bak"), hours: 2);
        var young = Aged(Path.Combine(folder, $".images-replace-{Guid.NewGuid():N}.jpg.tmp"), hours: 0);
        var gallery = Aged(Path.Combine(folder, ".images-gallery.json"), hours: 2);
        // Named like a writer's file without its id, so someone else's.
        var others = new[] { ".images-notes.tmp", "project.images-tmp", ".images-replace-old.bak" }
            .Select(name => Aged(Path.Combine(folder, name), hours: 2)).ToArray();

        var tidied = LeftoverTidyService.CleanFolder(folder, recovery, DateTimeOffset.UtcNow);

        Assert.Equal(3, tidied);
        Assert.False(File.Exists(repack) || File.Exists(metadata) || File.Exists(sidecar));
        Assert.True(File.Exists(backup) && File.Exists(young) && File.Exists(gallery) && File.Exists(photo));
        Assert.All(others, other => Assert.True(File.Exists(other)));
        var records = recovery.ListRecent();
        Assert.Equal(3, records.Count(record => record.Title == Strings.LeftoverTidyTitle));
        var offer = Assert.Single(records, record => record.Kind == RecoveryOperationKind.LeftoverBackup);
        Assert.Equal(backup, offer.CurrentPath);
        Assert.Equal(".jpg", Path.GetExtension(offer.OriginalPath));
    }

    [Fact]
    public void CleanWorkFolders_DeletesOldEditCopies_AndLeavesCachesAndRunningEdits()
    {
        using var temp = TestDirectory.Create();
        var old = Folder(temp, $"repack-{Guid.NewGuid():N}", hours: 2);
        var rotate = Folder(temp, $"jpegtran-{Guid.NewGuid():N}", hours: 2);
        var running = Folder(temp, $"jpegtran-{Guid.NewGuid():N}", hours: 0);
        var filter = Folder(temp, $"gmic-{Guid.NewGuid():N}", hours: 2);
        var tiles = Folder(temp, "tiles", hours: 48);

        var removed = LeftoverTidyService.CleanWorkFolders(temp.Path, DateTimeOffset.UtcNow);

        Assert.Equal(2, removed);
        Assert.False(Directory.Exists(old) || Directory.Exists(rotate));
        Assert.True(Directory.Exists(running) && Directory.Exists(filter) && Directory.Exists(tiles));
    }

    [Fact]
    public void CleanWorkFolders_ForAPrivacyReset_TakesIdleEditCopiesAtOnce_ButNotAnOpenFilters()
    {
        using var temp = TestDirectory.Create();
        var idle = Folder(temp, $"encode-{Guid.NewGuid():N}", hours: 5.0 / 60);
        var running = Folder(temp, $"jpegtran-{Guid.NewGuid():N}", hours: 0);
        var filter = Folder(temp, $"filter-{Guid.NewGuid():N}", hours: 2);
        var tiles = Folder(temp, "tiles", hours: 48);

        var removed = LeftoverTidyService.CleanWorkFolders(temp.Path, DateTimeOffset.UtcNow, privacyReset: true);

        Assert.Equal(1, removed);
        Assert.False(Directory.Exists(idle));
        Assert.True(Directory.Exists(running) && Directory.Exists(filter) && Directory.Exists(tiles));
    }

    private static string Aged(string path, double hours)
    {
        File.WriteAllText(path, "left over");
        var when = DateTime.UtcNow.AddHours(-hours);
        File.SetCreationTimeUtc(path, when);
        File.SetLastWriteTimeUtc(path, when);
        return path;
    }

    private static string Folder(TestDirectory temp, string name, double hours)
    {
        var folder = Directory.CreateDirectory(Path.Combine(temp.Path, name)).FullName;
        Aged(Path.Combine(folder, "photo.jpg"), hours);
        var when = DateTime.UtcNow.AddHours(-hours);
        Directory.SetCreationTimeUtc(folder, when);
        Directory.SetLastWriteTimeUtc(folder, when);
        return folder;
    }
}
