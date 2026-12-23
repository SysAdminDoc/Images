using System.IO;
using Images.Services;

namespace Images.Tests;

public sealed class RecycleBinDeleteServiceTests
{
    [Fact]
    public void Delete_WhenConfirmationDisabled_SendsWithoutShowingDialog()
    {
        using var temp = TestDirectory.Create();
        var image = temp.WriteFile("photo.jpg");
        var settings = CreateSettings(temp);
        settings.SetBool(Keys.ConfirmRecycleBinDelete, false);
        var deleted = "";
        var service = new RecycleBinDeleteService(
            settings,
            sendToRecycleBin: path => deleted = path,
            confirmRecycleBinMove: (_, _) => throw new InvalidOperationException("Confirmation should be skipped."));

        var result = service.Delete(image);

        Assert.Equal(RecycleBinDeleteStatus.Deleted, result.Status);
        Assert.Equal("photo.jpg", result.FileName);
        Assert.Equal(image, deleted);
    }

    [Fact]
    public void Delete_WhenUserCancels_DoesNotSendToRecycleBin()
    {
        using var temp = TestDirectory.Create();
        var image = temp.WriteFile("photo.jpg");
        var sent = false;
        var service = new RecycleBinDeleteService(
            CreateSettings(temp),
            sendToRecycleBin: _ => sent = true,
            confirmRecycleBinMove: (_, _) => new ConfirmDialog.ConfirmationResult(Confirmed: false, DoNotAskAgain: false));

        var result = service.Delete(image);

        Assert.Equal(RecycleBinDeleteStatus.Canceled, result.Status);
        Assert.False(sent);
    }

    [Fact]
    public void Delete_WhenUserChecksDoNotAskAgain_PersistsPreference()
    {
        using var temp = TestDirectory.Create();
        var image = temp.WriteFile("photo.jpg");
        var settings = CreateSettings(temp);
        var service = new RecycleBinDeleteService(
            settings,
            sendToRecycleBin: _ => { },
            confirmRecycleBinMove: (_, _) => new ConfirmDialog.ConfirmationResult(Confirmed: true, DoNotAskAgain: true));

        var result = service.Delete(image);

        Assert.Equal(RecycleBinDeleteStatus.Deleted, result.Status);
        Assert.False(settings.GetBool(Keys.ConfirmRecycleBinDelete, true));
    }

    [Fact]
    public void Delete_WhenRecycleBinSendFails_ReturnsFailure()
    {
        using var temp = TestDirectory.Create();
        var image = temp.WriteFile("photo.jpg");
        var service = new RecycleBinDeleteService(
            CreateSettings(temp),
            sendToRecycleBin: _ => throw new IOException("locked"),
            confirmRecycleBinMove: (_, _) => new ConfirmDialog.ConfirmationResult(Confirmed: true, DoNotAskAgain: false));

        var result = service.Delete(image);

        Assert.Equal(RecycleBinDeleteStatus.Failed, result.Status);
        Assert.Equal("locked", result.ErrorMessage);
    }

    [Fact]
    public void Delete_WhenSendReportsCancel_ReturnsCanceled()
    {
        using var temp = TestDirectory.Create();
        var image = temp.WriteFile("photo.jpg");
        var settings = CreateSettings(temp);
        settings.SetBool(Keys.ConfirmRecycleBinDelete, false);
        var service = new RecycleBinDeleteService(
            settings,
            // Simulates the shell error dialog being canceled: the file is not
            // actually deleted.
            sendToRecycleBin: _ => throw new OperationCanceledException());

        var result = service.Delete(image);

        Assert.Equal(RecycleBinDeleteStatus.Canceled, result.Status);
        Assert.True(File.Exists(image));
    }

    [Fact]
    public void Delete_WhenPathIsMissing_ReturnsMissing()
    {
        using var temp = TestDirectory.Create();
        var service = new RecycleBinDeleteService(CreateSettings(temp));

        var result = service.Delete(Path.Combine(temp.Path, "missing.jpg"));

        Assert.Equal(RecycleBinDeleteStatus.Missing, result.Status);
    }

    [Fact]
    public void Delete_WithoutARecycleBin_MovesTheFileAndItsSidecarsToQuarantineAndRestoresThem()
    {
        using var temp = TestDirectory.Create();
        var folder = Directory.CreateDirectory(Path.Combine(temp.Path, "share")).FullName;
        var image = Path.Combine(folder, "photo.jpg");
        var bytes = Enumerable.Range(0, 5000).Select(value => (byte)(value * 7)).ToArray();
        File.WriteAllBytes(image, bytes);
        File.WriteAllText(image + ".xmp", "sidecar");
        var recovery = new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery"));
        var service = CreateServiceWithoutRecycleBin(temp, () => Path.Combine(temp.Path, "quarantine"), recovery);

        var result = service.Delete(image);

        Assert.Equal(RecycleBinDeleteStatus.Quarantined, result.Status);
        Assert.Empty(Directory.GetFiles(folder));
        var record = Assert.Single(recovery.ListRecent());
        Assert.Equal(result.RecoveryRecordId, record.Id);
        Assert.Equal(RecoveryOperationKind.Quarantine, record.Kind);
        Assert.StartsWith(Path.Combine(temp.Path, "quarantine"), record.CurrentPath, StringComparison.OrdinalIgnoreCase);

        Assert.Equal(RecoveryRestoreStatus.Restored, recovery.Restore(record.Id).Status);
        Assert.Equal(bytes, File.ReadAllBytes(image));
        Assert.Equal("sidecar", File.ReadAllText(image + ".xmp"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Delete_WithoutARecycleBinOrQuarantine_KeepsTheFile(bool quarantineRootIsAFile)
    {
        using var temp = TestDirectory.Create();
        var image = temp.WriteFile("photo.jpg");
        var blocker = temp.WriteFile("blocker");
        var recovery = new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery"));
        var service = CreateServiceWithoutRecycleBin(temp, () => quarantineRootIsAFile ? blocker : null, recovery);

        var result = service.Delete(image);

        Assert.Equal(RecycleBinDeleteStatus.QuarantineFailed, result.Status);
        Assert.Equal("photo.jpg", result.FileName);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
        Assert.True(File.Exists(image));
        Assert.Empty(recovery.ListRecent());
    }

    [Fact]
    public void Delete_OnARealNetworkPath_NeverDeletesForGood()
    {
        using var temp = TestDirectory.Create();
        var local = temp.WriteFile("photo.jpg");
        var bytes = File.ReadAllBytes(local);
        var image = NetworkPath(local);
        Assert.SkipUnless(File.Exists(image), "This account can't open the PC's own drive share.");
        File.SetAttributes(local, FileAttributes.ReadOnly);
        var settings = CreateSettings(temp);
        settings.SetBool(Keys.ConfirmRecycleBinDelete, false);
        var recovery = new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery"));
        var service = new RecycleBinDeleteService(
            settings,
            quarantine: new DuplicateCleanupService(() => Path.Combine(temp.Path, "quarantine")),
            recoveryCenter: recovery);

        var result = service.Delete(image);

        Assert.Equal(RecycleBinDeleteStatus.Quarantined, result.Status);
        Assert.False(File.Exists(local));
        var copy = Assert.Single(recovery.ListRecent()).CurrentPath;
        File.SetAttributes(copy, FileAttributes.Normal);
        Assert.Equal(bytes, File.ReadAllBytes(copy));
    }

    [Fact]
    public void Delete_WhenANetworkFileCannotBeRemoved_KeepsItAndLeavesNoCopy()
    {
        using var temp = TestDirectory.Create();
        var local = temp.WriteFile("photo.jpg");
        var image = NetworkPath(local);
        Assert.SkipUnless(File.Exists(image), "This account can't open the PC's own drive share.");
        var quarantine = Path.Combine(temp.Path, "quarantine");
        var service = CreateServiceWithoutRecycleBin(
            temp,
            () => quarantine,
            new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery")));

        RecycleBinDeleteResult result;
        using (new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.Read))
            result = service.Delete(image);

        Assert.Equal(RecycleBinDeleteStatus.QuarantineFailed, result.Status);
        Assert.True(File.Exists(local));
        Assert.Empty(Directory.GetFiles(quarantine, "photo*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData(2, 0, 0, "bin")]
    [InlineData(1, 1, 0, "bin Moved 1 file to quarantine because there is no Recycle Bin there. Recovery Center can restore them.")]
    [InlineData(0, 2, 0, "Moved 2 files to quarantine because there is no Recycle Bin there. Recovery Center can restore them.")]
    [InlineData(0, 1, 1, "bin Moved 1 file to quarantine because there is no Recycle Bin there. Recovery Center can restore them.")]
    public void DescribeResult_NamesQuarantineOnlyWhenItWasUsed(int recycled, int quarantined, int failed, string expected)
        => Assert.Equal(expected, RecycleBinDeleteService.DescribeResult("bin", recycled, quarantined, failed));

    private static string NetworkPath(string path)
        => $@"\\localhost\{path[0]}${path[2..]}";

    private static RecycleBinDeleteService CreateServiceWithoutRecycleBin(
        TestDirectory temp,
        Func<string?> quarantineRoot,
        RecoveryCenterService recovery)
    {
        var settings = CreateSettings(temp);
        settings.SetBool(Keys.ConfirmRecycleBinDelete, false);
        return new RecycleBinDeleteService(
            settings,
            sendToRecycleBin: path => throw new NoRecycleBinException(path),
            quarantine: new DuplicateCleanupService(quarantineRoot),
            recoveryCenter: recovery);
    }

    private static SettingsService CreateSettings(TestDirectory temp)
        => new(Path.Combine(temp.Path, "settings.db"));
}
