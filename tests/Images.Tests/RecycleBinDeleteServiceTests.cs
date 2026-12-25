using System.IO;
using Images.Services;

namespace Images.Tests;

public sealed class RecycleBinDeleteServiceTests
{
    [Fact]
    public void Delete_SendsAtOnceAndSaysWhereTheFileWent()
    {
        using var temp = TestDirectory.Create();
        var image = temp.WriteFile("photo.jpg");
        var deleted = "";
        var service = new RecycleBinDeleteService(
            sendToRecycleBin: path =>
            {
                deleted = path;
                return @"C:\$Recycle.Bin\S-1-5-21\$RABC123.jpg";
            });

        var result = service.Delete(image);

        Assert.Equal(RecycleBinDeleteStatus.Deleted, result.Status);
        Assert.Equal("photo.jpg", result.FileName);
        Assert.Equal(image, deleted);
        Assert.Equal(@"C:\$Recycle.Bin\S-1-5-21\$RABC123.jpg", result.RecycledPath);
    }

    [Fact]
    public void RecycledFile_CanBePutBackFromTheBinThroughRecoveryCenter()
    {
        using var temp = TestDirectory.Create();
        var folder = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
        var bin = Directory.CreateDirectory(Path.Combine(temp.Path, "bin")).FullName;
        var image = Path.Combine(folder, "photo.jpg");
        var bytes = Enumerable.Range(0, 3000).Select(value => (byte)(value * 3)).ToArray();
        File.WriteAllBytes(image, bytes);
        var recycled = Path.Combine(bin, "$RABC123.jpg");
        var info = Path.Combine(bin, "$IABC123.jpg");
        var recovery = new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery"));
        var service = new RecycleBinDeleteService(
            sendToRecycleBin: path =>
            {
                File.Move(path, recycled);
                File.WriteAllText(info, "shell index");
                return recycled;
            },
            recoveryCenter: recovery);

        var result = service.Delete(image);
        var record = recovery.RecordRecycleBin(image, "Sent to Recycle Bin", "test", result.RecycledPath);

        Assert.True(record.IsRestorable);
        Assert.False(File.Exists(image));
        Assert.Equal(RecoveryRestoreStatus.Restored, recovery.Restore(record.Id).Status);
        Assert.Equal(bytes, File.ReadAllBytes(image));
        Assert.False(File.Exists(recycled));
        Assert.False(File.Exists(info));
    }

    [Fact]
    public void RecycledFile_WithoutAKnownBinLocation_StaysAWindowsRecycleBinRestore()
    {
        using var temp = TestDirectory.Create();
        var image = temp.WriteFile("photo.jpg");
        var recovery = new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery"));

        var record = recovery.RecordRecycleBin(image, "Sent to Recycle Bin", "test");

        Assert.False(record.IsRestorable);
        Assert.Equal(RecoveryRestoreStatus.NotRestorable, recovery.Restore(record.Id).Status);
    }

    [Fact]
    public void Delete_WhenRecycleBinSendFails_ReturnsFailure()
    {
        using var temp = TestDirectory.Create();
        var image = temp.WriteFile("photo.jpg");
        var service = new RecycleBinDeleteService(sendToRecycleBin: _ => throw new IOException("locked"));

        var result = service.Delete(image);

        Assert.Equal(RecycleBinDeleteStatus.Failed, result.Status);
        Assert.Equal("locked", result.ErrorMessage);
    }

    [Fact]
    public void Delete_WhenSendReportsCancel_ReturnsCanceled()
    {
        using var temp = TestDirectory.Create();
        var image = temp.WriteFile("photo.jpg");
        var service = new RecycleBinDeleteService(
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
        var service = new RecycleBinDeleteService(sendToRecycleBin: _ => throw new InvalidOperationException("Nothing should be sent."));

        var result = service.Delete(Path.Combine(temp.Path, "missing.jpg"));

        Assert.Equal(RecycleBinDeleteStatus.Missing, result.Status);
    }

    // V140-86: one Undo after a Recycle Bin cleanup brings back what is still in the bin and names
    // what was emptied from it since.
    [Fact]
    public void RestoreBatch_PutsBackWhatIsStillInTheBin_AndNamesWhatIsNot()
    {
        using var temp = TestDirectory.Create();
        var recovery = new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery"));
        var bin = Directory.CreateDirectory(Path.Combine(temp.Path, "bin")).FullName;
        var kept = temp.WriteFile("kept.jpg");
        var gone = temp.WriteFile("gone.jpg");
        var keptInBin = Path.Combine(bin, "$RKEPT01.jpg");
        var goneInBin = Path.Combine(bin, "$RGONE01.jpg");
        File.Move(kept, keptInBin);
        File.Move(gone, goneInBin);
        recovery.RecordRecycleBin(kept, "Sent to Recycle Bin", "test", keptInBin, "batch-1");
        recovery.RecordRecycleBin(gone, "Sent to Recycle Bin", "test", goneInBin, "batch-1");
        File.Delete(goneInBin);

        var result = recovery.RestoreBatch("batch-1");

        Assert.Equal(1, result.RestoredCount);
        Assert.Equal(1, result.FailedCount);
        Assert.True(File.Exists(kept));
        Assert.EndsWith("couldn't come back: gone.jpg.", result.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("kept.jpg", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Delete_WithoutARecycleBin_PutsTheQuarantineRecordInTheGivenGroup()
    {
        using var temp = TestDirectory.Create();
        var image = temp.WriteFile("photo.jpg");
        var recovery = new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery"));
        var service = CreateServiceWithoutRecycleBin(() => Path.Combine(temp.Path, "quarantine"), recovery);

        var result = service.Delete(image, batchId: "batch-1");

        Assert.Equal(RecycleBinDeleteStatus.Quarantined, result.Status);
        Assert.Equal("batch-1", Assert.Single(recovery.ListRecent()).BatchId);
        Assert.Equal(1, recovery.RestoreBatch("batch-1").RestoredCount);
        Assert.True(File.Exists(image));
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
        var service = CreateServiceWithoutRecycleBin(() => Path.Combine(temp.Path, "quarantine"), recovery);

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
        var service = CreateServiceWithoutRecycleBin(() => quarantineRootIsAFile ? blocker : null, recovery);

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
        var recovery = new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery"));
        var service = new RecycleBinDeleteService(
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

    [Fact]
    public void AThousandFiles_GoInTenShellCalls_EachWithItsOwnResult()
    {
        using var temp = TestDirectory.Create();
        var folders = new[] { Directory.CreateDirectory(Path.Combine(temp.Path, "a")).FullName, Directory.CreateDirectory(Path.Combine(temp.Path, "b")).FullName };
        var paths = Enumerable.Range(0, 1000).Select(i => Path.Combine(folders[i % 2], $"dup{i}.jpg")).ToList();
        foreach (var path in paths)
            File.WriteAllBytes(path, [1]);
        paths.Insert(500, Path.Combine(folders[0], "gone.jpg"));
        var calls = new List<int>();
        var service = new RecycleBinDeleteService(
            sendAllToRecycleBin: files =>
            {
                calls.Add(files.Count);
                foreach (var file in files)
                    File.Delete(file);
                return files.Select(file => (string?)("$R" + Path.GetFileName(file))).ToArray();
            },
            recoveryCenter: new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery")));
        var reported = new List<int>();

        var results = service.DeleteMany(paths, progress: new SynchronousProgress(reported.Add));

        Assert.Equal(Enumerable.Repeat(100, 10), calls);
        Assert.Equal(RecycleBinDeleteStatus.Missing, results[500].Status);
        Assert.All(results.Where((_, i) => i != 500), result => Assert.Equal(RecycleBinDeleteStatus.Deleted, result.Status));
        Assert.Equal("$Rdup999.jpg", results[^1].RecycledPath);
        Assert.Equal(1001, reported[^1]);
    }

    [Fact]
    public void AChunkTheShellTurnsDown_GoesFileByFile_SoOneLockedFileNeverFailsTheRest()
    {
        using var temp = TestDirectory.Create();
        var paths = Enumerable.Range(0, 3).Select(i => Path.Combine(temp.Path, $"p{i}.jpg")).ToArray();
        foreach (var path in paths)
            File.WriteAllBytes(path, [1]);
        var service = new RecycleBinDeleteService(
            sendAllToRecycleBin: files =>
            {
                if (files.Contains(paths[1]))
                    throw new IOException("The file is in use.");
                foreach (var file in files)
                    File.Delete(file);
                return files.Select(_ => (string?)null).ToArray();
            },
            recoveryCenter: new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery")));

        var results = service.DeleteMany(paths);

        Assert.Equal(
            new[] { RecycleBinDeleteStatus.Deleted, RecycleBinDeleteStatus.Failed, RecycleBinDeleteStatus.Deleted },
            results.Select(result => result.Status));
        Assert.True(File.Exists(paths[1]));
    }

    private sealed class SynchronousProgress(Action<int> report) : IProgress<int>
    {
        public void Report(int value) => report(value);
    }

    private static string NetworkPath(string path)
        => $@"\\localhost\{path[0]}${path[2..]}";

    private static RecycleBinDeleteService CreateServiceWithoutRecycleBin(
        Func<string?> quarantineRoot,
        RecoveryCenterService recovery)
        => new(
            sendToRecycleBin: path => throw new NoRecycleBinException(path),
            quarantine: new DuplicateCleanupService(quarantineRoot),
            recoveryCenter: recovery);
}
