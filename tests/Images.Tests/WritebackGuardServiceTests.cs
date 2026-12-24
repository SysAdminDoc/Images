using System.IO;
using Images.Services;

namespace Images.Tests;

public sealed class WritebackGuardServiceTests
{
    [Theory]
    [InlineData("none", WritebackBackupMode.None)]
    [InlineData("same-folder", WritebackBackupMode.SameFolder)]
    [InlineData("app-local", WritebackBackupMode.AppLocal)]
    [InlineData("unknown", WritebackBackupMode.AppLocal)]
    public void GetBackupMode_ParsesSettingCorrectly(string settingValue, WritebackBackupMode expected)
    {
        using var temp = TestDirectory.Create();
        var settings = new SettingsService(Path.Combine(temp.Path, "settings.db"));
        settings.SetString("writeback.backup-policy", settingValue);

        var mode = WritebackGuardService.GetBackupMode(settings);

        Assert.Equal(expected, mode);
    }

    [Fact]
    public void CreateBackup_SameFolder_CreatesBackupFile()
    {
        using var temp = TestDirectory.Create();
        var source = temp.WriteFile("photo.jpg", "image-data");

        var backupPath = WritebackGuardService.CreateBackup(source, WritebackBackupMode.SameFolder);

        Assert.NotNull(backupPath);
        Assert.True(File.Exists(backupPath));
        Assert.Equal("image-data", File.ReadAllText(backupPath));
        Assert.Contains("_backup_", Path.GetFileName(backupPath));
    }

    [Fact]
    public void CreateBackup_None_ReturnsNull()
    {
        using var temp = TestDirectory.Create();
        var source = temp.WriteFile("photo.jpg", "image-data");

        var result = WritebackGuardService.CreateBackup(source, WritebackBackupMode.None);

        Assert.Null(result);
    }

    [Fact]
    public void CreateBackup_MissingFile_ReturnsNull()
    {
        var result = WritebackGuardService.CreateBackup(@"C:\nonexistent\file.jpg", WritebackBackupMode.SameFolder);

        Assert.Null(result);
    }

    [Fact]
    public void GetBackupMode_KeepsACopyOnAFreshProfile()
    {
        using var temp = TestDirectory.Create();
        var settings = new SettingsService(Path.Combine(temp.Path, "settings.db"));

        Assert.Equal(WritebackBackupMode.AppLocal, WritebackGuardService.GetBackupMode(settings));
    }

    [Fact]
    public void TrimBackups_DeletesTheOldestCopiesFirst()
    {
        using var temp = TestDirectory.Create();
        var oldest = temp.WriteFile("a_1.jpg", new string('a', 10));
        var middle = temp.WriteFile("b_2.jpg", new string('b', 10));
        var newest = temp.WriteFile("c_3.jpg", new string('c', 10));
        File.SetCreationTimeUtc(oldest, DateTime.UtcNow.AddHours(-3));
        File.SetCreationTimeUtc(middle, DateTime.UtcNow.AddHours(-2));

        WritebackGuardService.TrimBackups(temp.Path, capBytes: 25, keepPath: newest);

        Assert.False(File.Exists(oldest));
        Assert.True(File.Exists(middle));
        Assert.True(File.Exists(newest));
    }
}
