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

    // V140-308: a backup that doesn't say which photo it holds is offered once, and goes back in its
    // folder under the name the user types; a name with a folder in it is refused and moves nothing.
    [Fact]
    public void LeftoverBackup_IsOfferedOnce_AndRestoresUnderTheNameTheUserPicks()
    {
        using var temp = TestDirectory.Create();
        var folder = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
        var backup = Path.Combine(folder, $".images-jpegtran-backup-{Guid.NewGuid():N}.jpg");
        File.WriteAllText(backup, "only copy");
        var service = CreateService(Path.Combine(temp.Path, "recovery"));
        var record = Assert.IsType<RecoveryActionRecord>(service.RecordLeftoverBackup(backup, Path.Combine(folder, "Recovered photo.jpg"), "Kept", "Kept a backup."));
        Assert.Null(service.RecordLeftoverBackup(backup, Path.Combine(folder, "Recovered photo.jpg"), "Kept", "Kept a backup."));
        Assert.Equal(RecoveryOperationKind.LeftoverBackup, Assert.Single(service.ListRecent()).Kind);

        var refused = service.RestoreLeftoverBackup(record.Id, @"..\elsewhere.jpg");
        Assert.Equal(RecoveryRestoreStatus.Failed, refused.Status);
        Assert.True(File.Exists(backup));

        var result = service.RestoreLeftoverBackup(record.Id, "Beach 2024");

        var restored = Path.Combine(folder, "Beach 2024.jpg");
        Assert.Equal(RecoveryRestoreStatus.Restored, result.Status);
        Assert.Equal(restored, result.RestoredPath);
        Assert.Equal("only copy", File.ReadAllText(restored));
        Assert.False(File.Exists(backup));
        Assert.Equal(RecoveryActionRecord.StatusRestored, Assert.Single(service.ListRecent()).Status);
    }

    // V140-308: discarding a kept backup is the user's act; it goes through the Recycle Bin delete and
    // gets a record of its own there, so even a discarded backup can come back.
    [Fact]
    public void LeftoverBackup_Discard_SendsItToTheBinAndKeepsAWayBack()
    {
        using var temp = TestDirectory.Create();
        var folder = Directory.CreateDirectory(Path.Combine(temp.Path, "photos")).FullName;
        var bin = Directory.CreateDirectory(Path.Combine(temp.Path, "bin")).FullName;
        var backup = Path.Combine(folder, $".images-jpegtran-backup-{Guid.NewGuid():N}.jpg");
        File.WriteAllText(backup, "only copy");
        var service = CreateService(Path.Combine(temp.Path, "recovery"));
        var record = service.RecordLeftoverBackup(backup, Path.Combine(folder, "Recovered photo.jpg"), "Kept", "Kept a backup.")!;
        var recycled = Path.Combine(bin, "$R123456.jpg");

        var result = service.DiscardLeftoverBackup(record.Id, path =>
        {
            File.Move(path, recycled);
            return RecycleBinDeleteResult.Deleted(Path.GetFileName(path), recycled);
        });

        Assert.Equal(RecoveryRestoreStatus.Discarded, result.Status);
        Assert.False(File.Exists(backup));
        var records = service.ListRecent();
        var discarded = Assert.Single(records, item => item.Id == record.Id);
        Assert.Equal(RecoveryActionRecord.StatusDiscarded, discarded.Status);
        Assert.False(discarded.CanRestoreNow);
        Assert.Equal(RecoveryRestoreStatus.NotRestorable, service.Restore(record.Id).Status);
        var wayBack = Assert.Single(records, item => item.Kind == RecoveryOperationKind.RecycleBin);
        Assert.Equal(RecoveryRestoreStatus.Restored, service.Restore(wayBack.Id).Status);
        Assert.Equal("only copy", File.ReadAllText(backup));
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

    private const string WriterRootVariable = "IMAGES_TEST_RECOVERY_WRITER_ROOT";
    private const string WriterNameVariable = "IMAGES_TEST_RECOVERY_WRITER_NAME";
    private const string WriterReadyVariable = "IMAGES_TEST_RECOVERY_WRITER_READY";
    private const string WriterGoVariable = "IMAGES_TEST_RECOVERY_WRITER_GO";
    private const int EntriesPerWriter = 1_000;

    [Fact]
    public void TwoProcessesWritingAtOnce_LeaveEveryEntryReadable()
    {
        using var temp = TestDirectory.Create();
        var root = Path.Combine(temp.Path, "recovery");
        var id = Guid.NewGuid().ToString("N");
        using var ready = new System.Threading.Semaphore(0, 2, @"Local\Images-test-ready-" + id);
        using var go = new System.Threading.EventWaitHandle(false, System.Threading.EventResetMode.ManualReset, @"Local\Images-test-go-" + id);
        var writers = new[] { "first", "second" }.Select(name => StartWriter(root, name, id)).ToArray();
        try
        {
            // Both processes are ready to write before either starts, so their writes overlap.
            Assert.True(ready.WaitOne(TimeSpan.FromMinutes(5)) && ready.WaitOne(TimeSpan.FromMinutes(5)), "the writer processes didn't start");
            go.Set();
            foreach (var (writer, output) in writers)
            {
                Assert.True(writer.WaitForExit(TimeSpan.FromMinutes(5)), "a writer process didn't finish");
                writer.WaitForExit();
                Assert.True(writer.ExitCode == 0, $"a writer process failed: {output}");
            }
        }
        finally
        {
            foreach (var (writer, _) in writers)
            {
                if (!writer.HasExited)
                    writer.Kill(entireProcessTree: true);
                writer.Dispose();
            }
        }

        var records = CreateService(root).ListRecent(int.MaxValue);

        Assert.Equal(2 * EntriesPerWriter, records.Count);
        Assert.Equal(EntriesPerWriter, records.Count(record => record.Title == "first"));
        Assert.Equal(EntriesPerWriter, records.Count(record => record.Title == "second"));
    }

    /// <summary>
    /// The other half of <see cref="TwoProcessesWritingAtOnce_LeaveEveryEntryReadable"/>, run in a
    /// process of its own. Does nothing when a test run reaches it on its own.
    /// </summary>
    [Fact]
    public void WriterProcess_RecordsItsEntriesWhenStartedByTheTwoProcessTest()
    {
        if (Environment.GetEnvironmentVariable(WriterRootVariable) is not { Length: > 0 } root)
            return;

        var name = Environment.GetEnvironmentVariable(WriterNameVariable)!;
        using (var ready = System.Threading.Semaphore.OpenExisting(Environment.GetEnvironmentVariable(WriterReadyVariable)!))
            ready.Release();
        using (var go = System.Threading.EventWaitHandle.OpenExisting(Environment.GetEnvironmentVariable(WriterGoVariable)!))
            Assert.True(go.WaitOne(TimeSpan.FromMinutes(5)));

        var service = new RecoveryCenterService(() => root);
        for (var i = 0; i < EntriesPerWriter; i++)
            service.RecordQuarantine($@"C:\photos\{name}-{i}.jpg", $@"C:\quarantine\{name}-{i}.jpg", name, "Moved.");
    }

    private static (System.Diagnostics.Process Process, System.Text.StringBuilder Output) StartWriter(string root, string name, string id)
    {
        var start = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
        };
        start.ArgumentList.Add("-method");
        start.ArgumentList.Add($"{typeof(RecoveryCenterServiceTests).FullName}.{nameof(WriterProcess_RecordsItsEntriesWhenStartedByTheTwoProcessTest)}");
        start.Environment[WriterRootVariable] = root;
        start.Environment[WriterNameVariable] = name;
        start.Environment[WriterReadyVariable] = @"Local\Images-test-ready-" + id;
        start.Environment[WriterGoVariable] = @"Local\Images-test-go-" + id;
        var output = new System.Text.StringBuilder();
        var process = new System.Diagnostics.Process { StartInfo = start };
        // Read as it comes, so a full pipe never stalls the writer.
        process.OutputDataReceived += (_, line) =>
        {
            lock (output)
                output.AppendLine(line.Data);
        };
        process.Start();
        process.BeginOutputReadLine();
        return (process, output);
    }

    // V140-347: Undo puts the photo back but leaves a sidecar that was changed after the edit,
    // here a rating added since, and says so.
    [Fact]
    public void Restore_OfAWriteback_KeepsASidecarChangedSinceTheEdit()
    {
        using var temp = TestDirectory.Create();
        var photo = Path.Combine(temp.Path, "photo.jpg");
        var sidecar = photo + ".xmp";
        File.WriteAllBytes(photo, [1, 2, 3]);
        File.WriteAllText(sidecar, "<x:xmpmeta>before</x:xmpmeta>");
        var backup = WritebackGuardService.CreateBackup(photo, WritebackBackupMode.SameFolder)!;
        File.WriteAllBytes(photo, [4, 5, 6, 7]);
        File.WriteAllText(sidecar, "<x:xmpmeta>written</x:xmpmeta>");
        var service = new RecoveryCenterService(() => Path.Combine(temp.Path, "app"));
        var record = service.RecordWriteback(photo, "Rotate", "Turned it", backup);
        File.WriteAllText(sidecar, "<x:xmpmeta>written, then rated 4 stars</x:xmpmeta>");

        var result = service.Restore(record.Id);

        Assert.Equal(RecoveryRestoreStatus.Restored, result.Status);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(photo));
        Assert.Equal("<x:xmpmeta>written, then rated 4 stars</x:xmpmeta>", File.ReadAllText(sidecar));
        Assert.Contains("photo.jpg.xmp", result.Message, StringComparison.Ordinal);
    }

    // A record that doesn't know the sidecar as the edit left it (v0.2.33 kept only "photo.jpg.xmp")
    // never writes over a stem sidecar that may hold ratings added since.
    [Fact]
    public void Restore_OfAWritebackWithoutTheSidecarsIdentity_KeepsAStemSidecar()
    {
        using var temp = TestDirectory.Create();
        var photo = Path.Combine(temp.Path, "photo.jpg");
        var stem = Path.Combine(temp.Path, "photo.xmp");
        File.WriteAllBytes(photo, [1, 2, 3]);
        File.WriteAllText(photo + ".xmp", "<x:xmpmeta>before</x:xmpmeta>");
        var backup = WritebackGuardService.CreateBackup(photo, WritebackBackupMode.SameFolder)!;
        File.WriteAllBytes(photo, [4, 5, 6, 7]);
        File.Delete(photo + ".xmp");
        var service = new RecoveryCenterService(() => Path.Combine(temp.Path, "app"));
        var record = service.RecordWriteback(photo, "Rotate", "Turned it", backup);
        Assert.Null(record.SidecarFile);
        File.WriteAllText(stem, "<x:xmpmeta>rated 4 stars since</x:xmpmeta>");

        var result = service.Restore(record.Id);

        Assert.Equal(RecoveryRestoreStatus.Restored, result.Status);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(photo));
        Assert.Equal("<x:xmpmeta>rated 4 stars since</x:xmpmeta>", File.ReadAllText(stem));
        Assert.Contains("photo.xmp", result.Message, StringComparison.Ordinal);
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
