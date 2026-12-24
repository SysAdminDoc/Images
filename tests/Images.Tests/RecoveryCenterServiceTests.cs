using System.IO;
using Images.Services;

namespace Images.Tests;

public sealed class RecoveryCenterServiceTests
{
    [Fact]
    public void Restore_QuarantineRecordMovesFileBackToOriginalPath()
    {
        using var temp = TestDirectory.Create();
        var original = Path.Combine(temp.Path, "photo.png");
        var quarantine = Path.Combine(temp.Path, "quarantine", "photo.png");
        Directory.CreateDirectory(Path.GetDirectoryName(quarantine)!);
        File.WriteAllText(quarantine, "image");
        var service = CreateService(temp.Path);
        var record = service.RecordQuarantine(original, quarantine, "Duplicate quarantine", "Moved by duplicate cleanup.");

        var result = service.Restore(record.Id);

        Assert.Equal(RecoveryRestoreStatus.Restored, result.Status);
        Assert.Equal(original, result.RestoredPath);
        Assert.True(File.Exists(original));
        Assert.False(File.Exists(quarantine));
        Assert.Equal("image", File.ReadAllText(original));
        Assert.Equal(RecoveryActionRecord.StatusRestored, Assert.Single(service.ListRecent()).Status);
    }

    [Fact]
    public void Restore_WhenOriginalExistsUsesConflictSafeRestoredName()
    {
        using var temp = TestDirectory.Create();
        var original = Path.Combine(temp.Path, "photo.png");
        var moved = Path.Combine(temp.Path, "moved", "photo.png");
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        File.WriteAllText(original, "existing");
        File.WriteAllText(moved, "moved");
        var service = CreateService(temp.Path);
        var record = service.RecordMove(original, moved, "Moved image", "Moved to another folder.");

        var result = service.Restore(record.Id);

        var restored = Path.Combine(temp.Path, "photo (restored).png");
        Assert.Equal(RecoveryRestoreStatus.Restored, result.Status);
        Assert.Equal(restored, result.RestoredPath);
        Assert.Equal("existing", File.ReadAllText(original));
        Assert.Equal("moved", File.ReadAllText(restored));
    }

    [Fact]
    public void Restore_MoveRecordRestoresSidecarsBesideImage()
    {
        using var temp = TestDirectory.Create();
        var original = Path.Combine(temp.Path, "source", "photo.jpg");
        var moved = Path.Combine(temp.Path, "destination", "photo.jpg");
        var movedSidecar = moved + ".xmp";
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        File.WriteAllText(moved, "image");
        File.WriteAllText(movedSidecar, "sidecar");
        var service = CreateService(temp.Path);
        var record = service.RecordMove(
            original,
            moved,
            "Moved image",
            "Moved image and sidecar.",
            [new RecoverySidecarMove(original + ".xmp", movedSidecar)]);

        var result = service.Restore(record.Id);

        Assert.Equal(RecoveryRestoreStatus.Restored, result.Status);
        Assert.True(File.Exists(original));
        Assert.True(File.Exists(original + ".xmp"));
        Assert.Equal("sidecar", File.ReadAllText(original + ".xmp"));
        Assert.False(File.Exists(movedSidecar));
    }

    [Fact]
    public void Restore_QuarantineRecordRestoresSidecarsBesideImage()
    {
        using var temp = TestDirectory.Create();
        var original = Path.Combine(temp.Path, "source", "photo.jpg");
        var quarantine = Path.Combine(temp.Path, "quarantine", "photo.jpg");
        var quarantineSidecar = quarantine + ".xmp";
        Directory.CreateDirectory(Path.GetDirectoryName(quarantine)!);
        File.WriteAllText(quarantine, "image");
        File.WriteAllText(quarantineSidecar, "sidecar");
        var service = CreateService(temp.Path);
        var record = service.RecordQuarantine(
            original,
            quarantine,
            "Quarantined image",
            "Moved image and sidecar.",
            [new RecoverySidecarMove(original + ".xmp", quarantineSidecar)]);

        var result = service.Restore(record.Id);

        Assert.Equal(RecoveryRestoreStatus.Restored, result.Status);
        Assert.True(File.Exists(original));
        Assert.True(File.Exists(original + ".xmp"));
        Assert.Equal("sidecar", File.ReadAllText(original + ".xmp"));
        Assert.False(File.Exists(quarantineSidecar));
    }

    [Fact]
    public void Restore_WhenCurrentPathIsMissingMarksRecordMissing()
    {
        using var temp = TestDirectory.Create();
        var service = CreateService(temp.Path);
        var record = service.RecordMove(
            Path.Combine(temp.Path, "source.png"),
            Path.Combine(temp.Path, "missing.png"),
            "Moved image",
            "Moved to another folder.");

        var result = service.Restore(record.Id);

        Assert.Equal(RecoveryRestoreStatus.MissingCurrentPath, result.Status);
        Assert.Equal(RecoveryActionRecord.StatusMissing, Assert.Single(service.ListRecent()).Status);
    }

    [Fact]
    public void Restore_WritebackRecordExplainsThatItIsNotRestorable()
    {
        using var temp = TestDirectory.Create();
        var service = CreateService(temp.Path);
        var record = service.RecordWriteback(
            Path.Combine(temp.Path, "photo.png"),
            "Crop writeback",
            "The file was overwritten by crop.");

        var result = service.Restore(record.Id);

        Assert.Equal(RecoveryRestoreStatus.NotRestorable, result.Status);
        Assert.Contains("No copy was kept", result.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Restore_FindsRecordsBeyondDefaultRecentLimit()
    {
        using var temp = TestDirectory.Create();
        var now = new DateTimeOffset(2026, 5, 17, 12, 0, 0, TimeSpan.Zero);
        var service = new RecoveryCenterService(() => temp.Path, () => now);
        var original = Path.Combine(temp.Path, "photo.png");
        var moved = Path.Combine(temp.Path, "moved", "photo.png");
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        File.WriteAllText(moved, "image");
        var record = service.RecordMove(original, moved, "Moved image", "Moved to another folder.");

        for (var i = 0; i < 205; i++)
        {
            now = now.AddMinutes(1);
            service.RecordWriteback(
                Path.Combine(temp.Path, $"writeback-{i}.png"),
                "Writeback",
                "Later writeback record.");
        }

        Assert.DoesNotContain(service.ListRecent(), item => item.Id == record.Id);
        Assert.Equal(moved, service.ResolveRevealPath(record.Id));

        var result = service.Restore(record.Id);

        Assert.Equal(RecoveryRestoreStatus.Restored, result.Status);
        Assert.Equal(original, result.RestoredPath);
        Assert.True(File.Exists(original));
        Assert.Equal("image", File.ReadAllText(original));
    }

    [Fact]
    public void Restore_RepeatedStatusUpdatesCompactDuplicateLogRecords()
    {
        using var temp = TestDirectory.Create();
        var service = CreateService(temp.Path);
        var record = service.RecordMove(
            Path.Combine(temp.Path, "source.png"),
            Path.Combine(temp.Path, "missing.png"),
            "Moved image",
            "Moved to another folder.");

        for (var i = 0; i < 600; i++)
        {
            var result = service.Restore(record.Id);
            Assert.Equal(RecoveryRestoreStatus.MissingCurrentPath, result.Status);
        }

        var logPath = Path.Combine(temp.Path, "recovery-log.jsonl");
        Assert.InRange(File.ReadAllLines(logPath).Length, 1, 200);

        var afterCompaction = service.Restore(record.Id);
        Assert.Equal(RecoveryRestoreStatus.MissingCurrentPath, afterCompaction.Status);
    }

    [Fact]
    public void ConcurrentServiceInstances_PersistEveryRecoveryRecord()
    {
        using var temp = TestDirectory.Create();
        const int recordCount = 200;
        var services = Enumerable.Range(0, 8)
            .Select(_ => CreateService(temp.Path))
            .ToArray();
        var recordedIds = new System.Collections.Concurrent.ConcurrentBag<string>();

        Parallel.For(0, recordCount, index =>
        {
            var record = services[index % services.Length].RecordWriteback(
                Path.Combine(temp.Path, $"photo-{index}.png"),
                "Concurrent writeback",
                $"Writeback {index}.");
            recordedIds.Add(record.Id);
        });

        var persisted = CreateService(temp.Path).ListRecent(recordCount);
        Assert.Equal(recordCount, recordedIds.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(recordCount, persisted.Count);
        Assert.Empty(recordedIds.Except(persisted.Select(record => record.Id), StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void Restore_WhenAnotherFileTookThePath_RefusesUntilTheRecordedFileIsBack()
    {
        using var temp = TestDirectory.Create();
        var original = Path.Combine(temp.Path, "photo.png");
        var moved = temp.WriteFile("moved.png", "image");
        var modified = File.GetLastWriteTimeUtc(moved);
        var service = CreateService(temp.Path);
        var record = service.RecordMove(original, moved, "Moved image", "Moved to another folder.");
        File.WriteAllText(moved, "someone else's picture");

        var refused = service.Restore(record.Id);

        Assert.Equal(RecoveryRestoreStatus.FileChanged, refused.Status);
        Assert.Contains(moved, refused.Message, StringComparison.Ordinal);
        Assert.Null(refused.RestoredPath);
        Assert.False(File.Exists(original));
        Assert.Equal("someone else's picture", File.ReadAllText(moved));

        File.WriteAllText(moved, "image");
        File.SetLastWriteTimeUtc(moved, modified);

        Assert.Equal(RecoveryRestoreStatus.Restored, service.Restore(record.Id).Status);
        Assert.Equal("image", File.ReadAllText(original));
    }

    [Fact]
    public void Restore_WhenOnlyTheModifiedTimeDiffers_Refuses()
    {
        using var temp = TestDirectory.Create();
        var moved = temp.WriteFile("moved.png", "image");
        var service = CreateService(temp.Path);
        var record = service.RecordQuarantine(Path.Combine(temp.Path, "photo.png"), moved, "Quarantined", "Quarantined.");
        File.WriteAllText(moved, "IMAGE");
        File.SetLastWriteTimeUtc(moved, DateTime.UtcNow.AddMinutes(5));

        Assert.Equal(RecoveryRestoreStatus.FileChanged, service.Restore(record.Id).Status);
        Assert.True(File.Exists(moved));
    }

    [Fact]
    public void Restore_WhenTheKeptCopyWasReplaced_LeavesTheChangedFileAlone()
    {
        using var temp = TestDirectory.Create();
        var photo = temp.WriteFile("photo.png", "cropped");
        var copy = temp.WriteFile("copy.png", "original");
        var service = CreateService(temp.Path);
        var record = service.RecordWriteback(photo, "Crop", "Cropped.", copy);
        File.WriteAllText(copy, "not the original at all");

        Assert.Equal(RecoveryRestoreStatus.FileChanged, service.Restore(record.Id).Status);
        Assert.Equal("cropped", File.ReadAllText(photo));
    }

    [Fact]
    public void Restore_WhenImagesChangedTheMovedFileItself_StillRestores()
    {
        using var temp = TestDirectory.Create();
        var original = Path.Combine(temp.Path, "photo.png");
        var renamed = temp.WriteFile("renamed.png", "image");
        var service = CreateService(temp.Path);
        var record = service.RecordRename(original, renamed, "Renamed image", "Renamed.");
        File.WriteAllText(renamed, "image, cropped here");
        service.RecordWriteback(renamed, "Crop", "Cropped.");

        Assert.Equal(RecoveryRestoreStatus.Restored, service.Restore(record.Id).Status);
        Assert.Equal("image, cropped here", File.ReadAllText(original));
    }

    [Fact]
    public void Restore_LogLineWithoutSizeAndTime_StillLoadsAndRestores()
    {
        using var temp = TestDirectory.Create();
        var original = Path.Combine(temp.Path, "photo.png");
        var moved = temp.WriteFile("moved.png", "image");
        File.WriteAllText(
            Path.Combine(temp.Path, "recovery-log.jsonl"),
            $$"""{"Id":"old","Kind":"Move","Title":"Moved image","Description":"Moved.","OriginalPath":{{System.Text.Json.JsonSerializer.Serialize(original)}},"CurrentPath":{{System.Text.Json.JsonSerializer.Serialize(moved)}},"Sidecars":[],"CreatedUtc":"2026-05-01T12:00:00+00:00","ExpiresUtc":null,"IsRestorable":true,"RestoreHint":"","Status":"Open","RestoredUtc":null,"RestoredPath":null}""" + "\n");
        var service = CreateService(temp.Path);

        Assert.Null(Assert.Single(service.ListRecent()).CurrentFile);
        Assert.Equal(RecoveryRestoreStatus.Restored, service.Restore("old").Status);
        Assert.Equal("image", File.ReadAllText(original));
    }

    [Fact]
    public void Compaction_DropsRestoredAndExpiredRecords_AndKeepsOpenOnes()
    {
        using var temp = TestDirectory.Create();
        var now = new DateTimeOffset(2026, 5, 17, 12, 0, 0, TimeSpan.Zero);
        var service = new RecoveryCenterService(() => temp.Path, () => now);
        var expired = service.RecordWriteback(Path.Combine(temp.Path, "old.png"), "Writeback", "Old.");
        now += RecoveryCenterService.MaxRecordAge / 2;
        var open = service.RecordMove(Path.Combine(temp.Path, "a.png"), temp.WriteFile("b.png"), "Moved image", "Open.");
        var restored = service.RecordMove(Path.Combine(temp.Path, "c.png"), temp.WriteFile("d.png"), "Moved image", "Restored.");
        Assert.Equal(RecoveryRestoreStatus.Restored, service.Restore(restored.Id).Status);
        now += RecoveryCenterService.MaxRecordAge / 2 + TimeSpan.FromDays(1);
        Assert.Contains(service.ListRecent(), record => record.Id == expired.Id);

        FillLogTo(service, temp.Path, RecoveryCenterService.CompactAfterBytes);

        var ids = service.ListRecent(int.MaxValue).Select(record => record.Id).ToArray();
        Assert.Contains(open.Id, ids);
        Assert.DoesNotContain(restored.Id, ids);
        Assert.DoesNotContain(expired.Id, ids);
    }

    [Fact]
    public void Append_BelowTheCompactionSize_NeverReadsTheLog()
    {
        using var temp = TestDirectory.Create();
        var reads = 0;
        var service = CreateCountingService(temp.Path, () => reads++);

        for (var i = 0; i < 20; i++)
            service.RecordWriteback(Path.Combine(temp.Path, $"photo-{i}.png"), "Writeback", "Small record.");

        Assert.Equal(0, reads);
        Assert.Equal(20, service.ListRecent().Count);
    }

    [Fact]
    public void Append_WhenEveryRecordIsStillWanted_DoesNotRereadTheLogEachTime()
    {
        using var temp = TestDirectory.Create();
        var reads = 0;
        var service = CreateCountingService(temp.Path, () => reads++);

        var written = FillLogTo(service, temp.Path, RecoveryCenterService.CompactAfterBytes + 16 * 1024);

        Assert.Equal(1, reads);
        Assert.Equal(written, service.ListRecent(int.MaxValue).Count);
    }

    private static int FillLogTo(RecoveryCenterService service, string root, long bytes)
    {
        var log = new FileInfo(Path.Combine(root, "recovery-log.jsonl"));
        long appended = 0;
        for (var i = 1; ; i++)
        {
            service.RecordWriteback(Path.Combine(root, $"fill-{i}.png"), "Writeback", new string('x', 1000));
            appended += 1000;
            log.Refresh();
            if (log.Length >= bytes || appended >= bytes)
                return i;
        }
    }

    private static RecoveryCenterService CreateCountingService(string root, Action onRead)
        => new(
            () => root,
            () => new DateTimeOffset(2026, 5, 17, 12, 0, 0, TimeSpan.Zero),
            path =>
            {
                onRead();
                return File.ReadAllLines(path);
            });

    private static RecoveryCenterService CreateService(string root)
        => new(() => root, () => new DateTimeOffset(2026, 5, 17, 12, 0, 0, TimeSpan.Zero));
}
