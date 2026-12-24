using System.IO;
using Images.Services;

namespace Images.Tests;

// Rename, move and delete of a RAW+JPEG pair act on both files and their sidecars, as one step.
public sealed class RawJpegPairFileOperationTests
{
    [Fact]
    public void PairSidecars_AreEachFilesOwnSidecarAndTheSharedStemSidecar()
    {
        using var temp = TestDirectory.Create();
        var (jpeg, raw) = WritePair(temp.Path, "IMG_1");
        var jpegSidecar = temp.WriteFile("IMG_1.jpg.xmp");
        var rawSidecar = temp.WriteFile("IMG_1.cr2.xmp");
        var stemSidecar = temp.WriteFile("IMG_1.xmp");
        temp.WriteFile("IMG_2.xmp");

        var sidecars = SidecarCompanionFiles.FindPairSidecars(jpeg, raw);

        Assert.Equal([jpegSidecar, rawSidecar, stemSidecar], sidecars);
    }

    [Fact]
    public void CommitPair_RenamesBothFilesAndTheirSidecars_AndOneUndoPutsThemAllBack()
    {
        using var temp = TestDirectory.Create();
        var (jpeg, raw) = WritePair(temp.Path, "IMG_1");
        File.WriteAllText(jpeg + ".xmp", "jpeg-sidecar");
        File.WriteAllText(Path.Combine(temp.Path, "IMG_1.xmp"), "raw-sidecar");
        var service = CreateRenameService(temp.Path);
        var renamed = new List<RenameService.UndoEntry>();
        service.Renamed += (_, entry) => renamed.Add(entry);

        var result = service.CommitPair(jpeg, raw, "Beach");

        Assert.Equal(Path.Combine(temp.Path, "Beach.jpg"), result.FinalPath);
        Assert.Equal(Path.Combine(temp.Path, "Beach.cr2"), result.Paired?.FinalPath);
        Assert.Equal(
            ["Beach.cr2", "Beach.jpg", "Beach.jpg.xmp", "Beach.xmp"],
            FileNames(temp.Path));
        Assert.Equal("jpeg-sidecar", File.ReadAllText(Path.Combine(temp.Path, "Beach.jpg.xmp")));
        Assert.Equal("raw-sidecar", File.ReadAllText(Path.Combine(temp.Path, "Beach.xmp")));
        var entry = Assert.Single(service.UndoHistory);
        Assert.Same(entry, Assert.Single(renamed));
        Assert.Equal(raw, entry.Paired?.FromPath);

        var reverted = service.Revert(entry);

        Assert.NotNull(reverted);
        Assert.Equal(jpeg, reverted.ToPath);
        Assert.Equal(raw, reverted.Paired?.ToPath);
        Assert.Equal(
            ["IMG_1.cr2", "IMG_1.jpg", "IMG_1.jpg.xmp", "IMG_1.xmp"],
            FileNames(temp.Path));
        Assert.Empty(service.UndoHistory);
    }

    [Fact]
    public void CommitPair_PicksANameThatIsFreeForBothFiles()
    {
        using var temp = TestDirectory.Create();
        var (jpeg, raw) = WritePair(temp.Path, "IMG_1");
        temp.WriteFile("Beach.cr2", "someone else's raw");
        var service = CreateRenameService(temp.Path);

        var result = service.CommitPair(jpeg, raw, "Beach");

        Assert.Equal(Path.Combine(temp.Path, "Beach (2).jpg"), result.FinalPath);
        Assert.Equal(Path.Combine(temp.Path, "Beach (2).cr2"), result.Paired?.FinalPath);
        Assert.Equal("someone else's raw", File.ReadAllText(Path.Combine(temp.Path, "Beach.cr2")));
        Assert.False(File.Exists(Path.Combine(temp.Path, "Beach.jpg")));
    }

    [Fact]
    public void CommitPair_WhenTheSecondFileCannotBeRenamed_PutsTheFirstBack()
    {
        using var temp = TestDirectory.Create();
        var (jpeg, raw) = WritePair(temp.Path, "IMG_1");
        var service = CreateRenameService(temp.Path);

        using (new FileStream(raw, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.ThrowsAny<IOException>(() => service.CommitPair(jpeg, raw, "Beach"));

        Assert.Equal(["IMG_1.cr2", "IMG_1.jpg"], FileNames(temp.Path));
        Assert.Empty(service.UndoHistory);
    }

    [Fact]
    public void MovingAPair_MovesBothFilesAndTheirSidecarsUnderANameFreeForBoth()
    {
        using var temp = TestDirectory.Create();
        var source = Directory.CreateDirectory(Path.Combine(temp.Path, "source")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(temp.Path, "destination")).FullName;
        var (jpeg, raw) = WritePair(source, "IMG_1");
        File.WriteAllText(jpeg + ".xmp", "jpeg-sidecar");
        File.WriteAllText(raw + ".xmp", "raw-sidecar");
        File.WriteAllText(Path.Combine(source, "IMG_1.xmp"), "stem-sidecar");
        File.WriteAllText(Path.Combine(destination, "IMG_1.cr2"), "already there");

        var result = new ImageFileTransferService().Transfer(jpeg, destination, ImageFileTransferMode.Move, raw);

        Assert.Equal(ImageFileTransferStatus.Succeeded, result.Status);
        Assert.Empty(Directory.GetFiles(source));
        Assert.Equal(Path.Combine(destination, "IMG_1 (2).jpg"), result.DestinationPath);
        Assert.Equal(raw, result.PairedSourcePath);
        Assert.Equal(Path.Combine(destination, "IMG_1 (2).cr2"), result.PairedDestinationPath);
        Assert.Equal(
            ["IMG_1 (2).cr2", "IMG_1 (2).cr2.xmp", "IMG_1 (2).jpg", "IMG_1 (2).jpg.xmp", "IMG_1 (2).xmp", "IMG_1.cr2"],
            FileNames(destination));
        Assert.Equal("stem-sidecar", File.ReadAllText(Path.Combine(destination, "IMG_1 (2).xmp")));
        Assert.Equal("already there", File.ReadAllText(Path.Combine(destination, "IMG_1.cr2")));
        Assert.Equal([Path.Combine(destination, "IMG_1 (2).jpg.xmp")], result.SidecarDestinationPaths);
        Assert.Equal(
            [Path.Combine(destination, "IMG_1 (2).cr2.xmp"), Path.Combine(destination, "IMG_1 (2).xmp")],
            result.PairedSidecarDestinationPaths.Order(StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void MovingAPair_WhenOneFileCannotMove_LeavesEveryFileWhereItWas()
    {
        using var temp = TestDirectory.Create();
        var source = Directory.CreateDirectory(Path.Combine(temp.Path, "source")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(temp.Path, "destination")).FullName;
        var (jpeg, raw) = WritePair(source, "IMG_1");
        File.WriteAllText(jpeg + ".xmp", "jpeg-sidecar");
        File.WriteAllText(Path.Combine(source, "IMG_1.xmp"), "stem-sidecar");

        ImageFileTransferResult result;
        using (new FileStream(raw, FileMode.Open, FileAccess.Read, FileShare.Read))
            result = new ImageFileTransferService().Transfer(jpeg, destination, ImageFileTransferMode.Move, raw);

        Assert.Equal(ImageFileTransferStatus.Failed, result.Status);
        Assert.Equal(["IMG_1.cr2", "IMG_1.jpg", "IMG_1.jpg.xmp", "IMG_1.xmp"], FileNames(source));
        Assert.Empty(Directory.GetFiles(destination));
    }

    [Fact]
    public void MovedPair_IsPutBackByOneBatchUndo()
    {
        using var temp = TestDirectory.Create();
        var source = Directory.CreateDirectory(Path.Combine(temp.Path, "source")).FullName;
        var destination = Directory.CreateDirectory(Path.Combine(temp.Path, "destination")).FullName;
        var (jpeg, raw) = WritePair(source, "IMG_1");
        File.WriteAllText(raw + ".xmp", "raw-sidecar");
        var recovery = new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery"));
        var result = new ImageFileTransferService().Transfer(jpeg, destination, ImageFileTransferMode.Move, raw);
        var batchId = Guid.NewGuid().ToString("N");
        recovery.RecordMove(result.SourcePath, result.DestinationPath, "Moved", "Moved the JPEG.", batchId: batchId);
        recovery.RecordMove(
            raw,
            result.PairedDestinationPath!,
            "Moved",
            "Moved the RAW file.",
            [new RecoverySidecarMove(raw + ".xmp", Assert.Single(result.PairedSidecarDestinationPaths))],
            batchId);

        var restored = recovery.RestoreBatch(batchId);

        Assert.Equal((2, 0), (restored.RestoredCount, restored.FailedCount));
        Assert.Equal(["IMG_1.cr2", "IMG_1.cr2.xmp", "IMG_1.jpg"], FileNames(source));
        Assert.Empty(Directory.GetFiles(destination));
    }

    [Fact]
    public void DeletingAPair_SendsBothFilesAndTheirSidecarsInOneRecycleBinOperation_AfterOneConfirmation()
    {
        using var temp = TestDirectory.Create();
        var (jpeg, raw) = WritePair(temp.Path, "IMG_1");
        var jpegSidecar = temp.WriteFile("IMG_1.jpg.xmp");
        var stemSidecar = temp.WriteFile("IMG_1.xmp");
        var confirmations = 0;
        var sends = new List<IReadOnlyList<string>>();
        var service = new RecycleBinDeleteService(
            CreateSettings(temp),
            confirmRecycleBinMove: (_, _) =>
            {
                confirmations++;
                return new ConfirmDialog.ConfirmationResult(Confirmed: true, DoNotAskAgain: false);
            },
            sendAllToRecycleBin: paths => sends.Add([.. paths]));

        var result = service.Delete(jpeg, pairedPath: raw);

        Assert.Equal(RecycleBinDeleteStatus.Deleted, result.Status);
        Assert.Equal("IMG_1.jpg and IMG_1.cr2", result.FileName);
        Assert.Equal(1, confirmations);
        Assert.Equal([jpeg, raw, jpegSidecar, stemSidecar], Assert.Single(sends));
    }

    [Fact]
    public void DeletingAPair_WithoutARecycleBin_QuarantinesBothAsOneBatch_ThatRestoresTogether()
    {
        using var temp = TestDirectory.Create();
        var folder = Directory.CreateDirectory(Path.Combine(temp.Path, "share")).FullName;
        var (jpeg, raw) = WritePair(folder, "IMG_1");
        File.WriteAllText(jpeg + ".xmp", "jpeg-sidecar");
        File.WriteAllText(Path.Combine(folder, "IMG_1.xmp"), "raw-sidecar");
        var recovery = new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery"));
        var settings = CreateSettings(temp);
        settings.SetBool(Keys.ConfirmRecycleBinDelete, false);
        var service = new RecycleBinDeleteService(
            settings,
            quarantine: new DuplicateCleanupService(() => Path.Combine(temp.Path, "quarantine")),
            recoveryCenter: recovery,
            sendAllToRecycleBin: paths => throw new NoRecycleBinException(paths[0]));

        var result = service.Delete(jpeg, pairedPath: raw);

        Assert.Equal(RecycleBinDeleteStatus.Quarantined, result.Status);
        Assert.Empty(Directory.GetFiles(folder));
        Assert.NotNull(result.BatchId);
        var records = recovery.ListRecent();
        Assert.Equal(2, records.Count);
        Assert.All(records, record => Assert.Equal(RecoveryOperationKind.Quarantine, record.Kind));

        var restored = recovery.RestoreBatch(result.BatchId);

        Assert.Equal((2, 0), (restored.RestoredCount, restored.FailedCount));
        Assert.Equal(["IMG_1.cr2", "IMG_1.jpg", "IMG_1.jpg.xmp", "IMG_1.xmp"], FileNames(folder));
        Assert.Equal("raw-sidecar", File.ReadAllText(Path.Combine(folder, "IMG_1.xmp")));
    }

    [Fact]
    public void DeletingAPairOnARealNetworkPath_QuarantinesBothAndNeverDeletesForGood()
    {
        using var temp = TestDirectory.Create();
        var (localJpeg, localRaw) = WritePair(temp.Path, "IMG_1");
        File.WriteAllText(Path.Combine(temp.Path, "IMG_1.xmp"), "raw-sidecar");
        var jpeg = NetworkPath(localJpeg);
        Assert.SkipUnless(File.Exists(jpeg), "This account can't open the PC's own drive share.");
        var recovery = new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery"));
        var settings = CreateSettings(temp);
        settings.SetBool(Keys.ConfirmRecycleBinDelete, false);
        var service = new RecycleBinDeleteService(
            settings,
            quarantine: new DuplicateCleanupService(() => Path.Combine(temp.Path, "quarantine")),
            recoveryCenter: recovery);

        var result = service.Delete(jpeg, pairedPath: NetworkPath(localRaw));

        Assert.Equal(RecycleBinDeleteStatus.Quarantined, result.Status);
        Assert.False(File.Exists(localJpeg));
        Assert.False(File.Exists(localRaw));
        Assert.False(File.Exists(Path.Combine(temp.Path, "IMG_1.xmp")));
        Assert.NotNull(result.BatchId);

        var restored = recovery.RestoreBatch(result.BatchId);

        Assert.Equal((2, 0), (restored.RestoredCount, restored.FailedCount));
        Assert.Equal("raw-sidecar", File.ReadAllText(Path.Combine(temp.Path, "IMG_1.xmp")));
        Assert.True(File.Exists(localJpeg));
        Assert.True(File.Exists(localRaw));
    }

    [Fact]
    public void DeletingAPair_WhenQuarantineFails_KeepsBothFiles()
    {
        using var temp = TestDirectory.Create();
        var (jpeg, raw) = WritePair(temp.Path, "IMG_1");
        var recovery = new RecoveryCenterService(() => Path.Combine(temp.Path, "recovery"));
        var settings = CreateSettings(temp);
        settings.SetBool(Keys.ConfirmRecycleBinDelete, false);
        var service = new RecycleBinDeleteService(
            settings,
            quarantine: new DuplicateCleanupService(() => null),
            recoveryCenter: recovery,
            sendAllToRecycleBin: paths => throw new NoRecycleBinException(paths[0]));

        var result = service.Delete(jpeg, pairedPath: raw);

        Assert.Equal(RecycleBinDeleteStatus.QuarantineFailed, result.Status);
        Assert.True(File.Exists(jpeg));
        Assert.True(File.Exists(raw));
        Assert.Empty(recovery.ListRecent());
    }

    private static (string Jpeg, string Raw) WritePair(string folder, string stem)
    {
        var jpeg = Path.Combine(folder, stem + ".jpg");
        var raw = Path.Combine(folder, stem + ".cr2");
        File.WriteAllText(jpeg, "jpeg");
        File.WriteAllText(raw, "raw");
        return (jpeg, raw);
    }

    private static string NetworkPath(string path)
        => $@"\\localhost\{path[0]}${path[2..]}";

    private static string[] FileNames(string folder)
        => [.. Directory.GetFiles(folder).Select(path => Path.GetFileName(path)).Order(StringComparer.OrdinalIgnoreCase)];

    private static RenameService CreateRenameService(string root)
        => new(new RecoveryCenterService(() => Path.Combine(root, "recovery")));

    private static SettingsService CreateSettings(TestDirectory temp)
        => new(Path.Combine(temp.Path, "settings.db"));
}
