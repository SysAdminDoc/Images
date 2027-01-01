using System.IO;
using Images.Localization;
using Images.Services;
using Images.ViewModels;

namespace Images.Tests;

[Collection("WpfSmoke")]
public sealed class SettingsViewModelTests
{
    [Fact]
    public void ThemeList_OffersEveryThemeItsHintNames()
    {
        using var temp = TestDirectory.Create();
        var settings = new SettingsService(Path.Combine(temp.Path, "settings.db"));
        var viewModel = new SettingsViewModel(settings);

        Assert.Equal(["dark", "latte", "high-contrast", "system"], viewModel.AvailableThemes.Select(theme => theme.Key));
        Assert.Contains("high contrast", Strings.SettingsThemeDescription, StringComparison.Ordinal);

        var highContrast = Assert.Single(viewModel.AvailableThemes, theme => theme.Key == "high-contrast");
        Assert.Equal("High contrast", highContrast.DisplayName);
        viewModel.SelectedTheme = highContrast;

        Assert.Same(highContrast, viewModel.SelectedTheme);
        Assert.Equal(AppThemeMode.HighContrast, ThemeService.ParseThemeMode(settings.GetString(Keys.ThemeMode, "dark")));
    }

    [Fact]
    public void GeneralAccessibilityAndArchiveSettingsPersistImmediately()
    {
        using var temp = TestDirectory.Create();
        var settings = new SettingsService(Path.Combine(temp.Path, "settings.db"));
        var viewModel = new SettingsViewModel(settings);

        viewModel.RememberWindowPlacement = false;
        viewModel.SelectedTheme = Assert.Single(viewModel.AvailableThemes, theme => theme.Key == "latte");
        viewModel.ReduceMotion = true;
        viewModel.ArchiveRightToLeft = true;
        viewModel.ArchiveOldScanFilter = true;
        viewModel.ArchiveSpreadMode = true;
        viewModel.ArchiveContinuousMode = true;

        Assert.False(settings.GetBool(Keys.RememberWindowPlacement, true));
        Assert.Equal("latte", settings.GetString(Keys.ThemeMode, "dark"));
        Assert.True(settings.GetBool(Keys.AccessibilityReduceMotion, false));
        Assert.True(settings.GetBool(Keys.ArchiveRightToLeft, false));
        Assert.True(settings.GetBool(Keys.ArchiveOldScanFilter, false));
        Assert.False(settings.GetBool(Keys.ArchiveSpreadMode, true));
        Assert.True(settings.GetBool(Keys.ArchiveContinuousMode, false));
        Assert.Equal(SettingsViewModel.SettingsStatusToneKind.Success, viewModel.SettingsStatusTone);
        Assert.Contains("Continuous archive reading", viewModel.SettingsStatusText, StringComparison.Ordinal);

        viewModel.ArchiveSpreadMode = true;
        Assert.True(settings.GetBool(Keys.ArchiveSpreadMode, false));
        Assert.False(settings.GetBool(Keys.ArchiveContinuousMode, true));
    }

    [Fact]
    public void RestoreLastSession_DefaultsOffAndPersistsWhenEnabled()
    {
        using var temp = TestDirectory.Create();
        var settings = new SettingsService(Path.Combine(temp.Path, "settings.db"));
        var viewModel = new SettingsViewModel(settings);

        Assert.False(viewModel.RestoreLastSession);
        Assert.False(settings.GetBool(Keys.RestoreLastSession, false));

        viewModel.RestoreLastSession = true;

        Assert.True(settings.GetBool(Keys.RestoreLastSession, false));
        Assert.Equal(SettingsViewModel.SettingsStatusToneKind.Success, viewModel.SettingsStatusTone);
    }

    [Fact]
    public void RawJpegPairing_DefaultsOffAndPersistsBothWays()
    {
        using var temp = TestDirectory.Create();
        var settings = new SettingsService(Path.Combine(temp.Path, "settings.db"));
        var viewModel = new SettingsViewModel(settings);

        Assert.False(viewModel.PairRawAndJpeg);

        viewModel.PairRawAndJpeg = true;

        Assert.True(settings.GetBool(Keys.PairRawAndJpeg, false));
        Assert.True(new SettingsViewModel(settings).PairRawAndJpeg);
        Assert.Equal(Strings.SettingsRawJpegPairOnStatus, viewModel.SettingsStatusText);

        viewModel.PairRawAndJpeg = false;

        Assert.False(settings.GetBool(Keys.PairRawAndJpeg, true));
        Assert.Equal(Strings.SettingsRawJpegPairOffStatus, viewModel.SettingsStatusText);
    }

    [Fact]
    public void DontEnlargeSmallPictures_DefaultsOffAndPersists()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "settings.db");
        var viewModel = new SettingsViewModel(new SettingsService(path));

        Assert.False(viewModel.DontEnlargeSmallPictures);

        viewModel.DontEnlargeSmallPictures = true;

        Assert.Equal(Strings.SettingsDontEnlargeSmallOnStatus, viewModel.SettingsStatusText);
        Assert.True(new SettingsViewModel(new SettingsService(path)).DontEnlargeSmallPictures);
        Assert.True(SettingsTransferService.IsPortableSetting(Keys.DontEnlargeSmallPictures));
    }

    [Fact]
    public void LoupeMagnification_DefaultsTo2xAndPersistsSelection()
    {
        using var temp = TestDirectory.Create();
        var settings = new SettingsService(Path.Combine(temp.Path, "settings.db"));
        var viewModel = new SettingsViewModel(settings);

        Assert.Equal(2.0, viewModel.SelectedLoupeMagnification.Factor, 3);

        var fourX = Assert.Single(viewModel.AvailableLoupeMagnifications, option => option.Factor == 4.0);
        viewModel.SelectedLoupeMagnification = fourX;

        Assert.Equal(4.0, settings.GetDouble(Keys.LoupeFactor, 2.0), 3);
        Assert.Equal(4.0, new SettingsViewModel(settings).SelectedLoupeMagnification.Factor, 3);
        Assert.Equal(SettingsViewModel.SettingsStatusToneKind.Success, viewModel.SettingsStatusTone);
    }

    [Fact]
    public void SemanticSearchLimit_DefaultsTo50000AndPersistsSelection()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "settings.db");
        var viewModel = new SettingsViewModel(new SettingsService(path));

        Assert.Equal("50000", viewModel.SelectedSemanticSearchLimit.Key);
        Assert.Contains(viewModel.SelectedSemanticSearchLimit, viewModel.AvailableSemanticSearchLimits);

        viewModel.SelectedSemanticSearchLimit = Assert.Single(
            viewModel.AvailableSemanticSearchLimits,
            option => option.Key == "250000");

        var reopened = new SettingsService(path);
        Assert.Equal("250000", new SettingsViewModel(reopened).SelectedSemanticSearchLimit.Key);
        Assert.Equal(250_000, SemanticSearchService.GetMaxSearchCandidates(reopened));
        Assert.Contains(viewModel.SelectedSemanticSearchLimit.DisplayName, viewModel.SettingsStatusText, StringComparison.Ordinal);

        reopened.SetInt(Keys.SemanticSearchMaxCandidates, 77);
        Assert.Equal("77", new SettingsViewModel(reopened).AvailableSemanticSearchLimits[0].Key);
        reopened.SetInt(Keys.SemanticSearchMaxCandidates, 0);
        Assert.Equal("50000", new SettingsViewModel(reopened).SelectedSemanticSearchLimit.Key);
    }

    [Fact]
    public void HdrToneMapOperator_DefaultsToReinhardAndPersistsSelection()
    {
        using var temp = TestDirectory.Create();
        var settings = new SettingsService(Path.Combine(temp.Path, "settings.db"));
        var viewModel = new SettingsViewModel(settings);
        var previous = ImageLoader.HdrToneMapOperator;

        try
        {
            Assert.Equal(ToneMapOperator.Reinhard, viewModel.SelectedToneMapOperator.Operator);

            var hable = Assert.Single(viewModel.AvailableToneMapOperators, option => option.Operator == ToneMapOperator.Hable);
            viewModel.SelectedToneMapOperator = hable;

            Assert.Equal("Hable", settings.GetString(Keys.HdrToneMapOperator));
            Assert.Equal(ToneMapOperator.Hable, new SettingsViewModel(settings).SelectedToneMapOperator.Operator);
            Assert.Equal(ToneMapOperator.Hable, ImageLoader.HdrToneMapOperator);
            Assert.Contains("Hable", viewModel.SettingsStatusText, StringComparison.Ordinal);
        }
        finally
        {
            ImageLoader.HdrToneMapOperator = previous;
        }
    }

    [Fact]
    public void HotkeysAndDiagnosticsSummariesExposeExpectedSettingsSections()
    {
        using var temp = TestDirectory.Create();
        var settings = new SettingsService(Path.Combine(temp.Path, "settings.db"));
        var viewModel = new SettingsViewModel(settings);

        Assert.Contains(viewModel.ShortcutRows, r => r.Id == CommandIds.BatchProcessor);
        Assert.Contains("editable shortcuts", viewModel.HotkeySummary, StringComparison.Ordinal);
        Assert.Contains("using their defaults", viewModel.HotkeySummary, StringComparison.Ordinal);
        Assert.Contains("Diagnostics", viewModel.DiagnosticsStorageSummary, StringComparison.Ordinal);
        Assert.Contains("codec report", viewModel.DiagnosticsStorageSummary, StringComparison.Ordinal);
    }

    [Fact]
    public void ShortcutRowsApplyRejectConflictsAndReset()
    {
        using var temp = TestDirectory.Create();
        var settings = new SettingsService(Path.Combine(temp.Path, "settings.db"));
        var viewModel = new SettingsViewModel(settings);
        var open = Assert.Single(viewModel.ShortcutRows, r => r.Id == CommandIds.Open);

        open.ShortcutText = "Ctrl+Shift+O";
        viewModel.ApplyShortcutCommand.Execute(open);

        Assert.Equal("O", settings.GetHotkey(CommandIds.Open)?.Key);
        Assert.Equal(SettingsViewModel.SettingsStatusToneKind.Success, viewModel.SettingsStatusTone);
        Assert.Contains(viewModel.ShortcutRows, r => r.Id == CommandIds.Open && r.ShortcutText == "Ctrl+Shift+O");
        Assert.Contains("customized", viewModel.HotkeySummary, StringComparison.Ordinal);

        var paste = Assert.Single(viewModel.ShortcutRows, r => r.Id == CommandIds.Paste);
        paste.ShortcutText = "Ctrl+Shift+O";
        viewModel.ApplyShortcutCommand.Execute(paste);

        Assert.Equal(SettingsViewModel.SettingsStatusToneKind.Warning, viewModel.SettingsStatusTone);
        Assert.Contains("already uses", viewModel.SettingsStatusText, StringComparison.Ordinal);

        open = Assert.Single(viewModel.ShortcutRows, r => r.Id == CommandIds.Open);
        viewModel.ResetShortcutCommand.Execute(open);

        Assert.Null(settings.GetHotkey(CommandIds.Open));
        Assert.Contains(viewModel.ShortcutRows, r => r.Id == CommandIds.Open && r.ShortcutText == "Ctrl+O");
    }

    [Fact]
    public void LocalStorageReset_ClearsAtOnceIntoQuarantineAndUndoPutsItBack()
    {
        using var temp = TestDirectory.Create();
        var settings = new SettingsService(Path.Combine(temp.Path, "settings.db"));
        File.WriteAllText(Path.Combine(temp.Path, "catalog.db"), "catalog");
        File.WriteAllText(Path.Combine(temp.Path, "semantic-index.db"), "semantic");
        var models = Directory.CreateDirectory(Path.Combine(temp.Path, "models"));
        File.WriteAllText(Path.Combine(models.FullName, "model.onnx"), "model");
        var tagGraph = temp.WriteFile("tag-graph.json", "{}");
        var viewModel = new SettingsViewModel(
            settings,
            new LocalDataStoreRegistry(() => temp.Path));

        Assert.Contains("Catalog:", viewModel.StorageDetail, StringComparison.Ordinal);
        Assert.Contains("Semantic index:", viewModel.StorageDetail, StringComparison.Ordinal);
        Assert.Contains("Local models:", viewModel.StorageDetail, StringComparison.Ordinal);

        viewModel.ClearDerivedDataCommand.Execute(null);

        Assert.False(File.Exists(Path.Combine(temp.Path, "catalog.db")));
        Assert.False(File.Exists(Path.Combine(temp.Path, "semantic-index.db")));
        Assert.True(File.Exists(Path.Combine(models.FullName, "model.onnx")));
        Assert.True(File.Exists(tagGraph));
        Assert.Equal(SettingsViewModel.SettingsStatusToneKind.Success, viewModel.SettingsStatusTone);
        Assert.Contains("quarantine", viewModel.SettingsStatusText, StringComparison.Ordinal);
        Assert.True(viewModel.StatusUndo.IsAvailable);
        Assert.True(viewModel.StatusUndo.UndoCommand.CanExecute(null));
        Assert.Equal(TimeSpan.FromSeconds(10), viewModel.StatusUndo.Window);

        viewModel.StatusUndo.UndoCommand.Execute(null);

        Assert.Equal("catalog", File.ReadAllText(Path.Combine(temp.Path, "catalog.db")));
        Assert.Equal("semantic", File.ReadAllText(Path.Combine(temp.Path, "semantic-index.db")));
        Assert.Equal(Strings.SettingsLocalDataRestored, viewModel.SettingsStatusText);
        Assert.False(viewModel.StatusUndo.IsAvailable);
    }

    // V140-314: the photos picked to stand for gallery stacks are kept in settings.db, which the
    // reset otherwise keeps. The reset takes them out and Undo puts them back.
    [Fact]
    public void LocalStorageReset_WipesChosenStackCovers_AndUndoPutsThemBack()
    {
        using var temp = TestDirectory.Create();
        var settings = new SettingsService(Path.Combine(temp.Path, "settings.db"));
        File.WriteAllText(Path.Combine(temp.Path, "catalog.db"), "catalog");
        var cover = Path.Combine(temp.Path, "b.jpg");
        GalleryStackCovers.Choose(settings, [Path.Combine(temp.Path, "a.jpg"), cover], cover);
        var viewModel = new SettingsViewModel(settings, new LocalDataStoreRegistry(() => temp.Path));

        viewModel.ClearDerivedDataCommand.Execute(null);

        Assert.Empty(GalleryStackCovers.Read(settings));
        Assert.Equal(SettingsViewModel.SettingsStatusToneKind.Success, viewModel.SettingsStatusTone);
        // V140-317: the status line says the covers went instead of saying every setting was kept.
        var withCovers = Strings.Get("SettingsLocalDataQuarantinedWithStackCoversFormat_One");
        Assert.StartsWith(withCovers[..withCovers.IndexOf("{0}", StringComparison.Ordinal)] + "1 ", viewModel.SettingsStatusText, StringComparison.Ordinal);
        Assert.EndsWith(withCovers[(withCovers.IndexOf("{2}", StringComparison.Ordinal) + 3)..], viewModel.SettingsStatusText, StringComparison.Ordinal);
        Assert.True(viewModel.StatusUndo.IsAvailable);

        viewModel.StatusUndo.UndoCommand.Execute(null);

        Assert.Equal([cover], GalleryStackCovers.Read(settings).Keys);

        // With no other store left to clear, the covers still go, the status says so, and Undo works.
        File.Delete(Path.Combine(temp.Path, "catalog.db"));
        viewModel.ClearDerivedDataCommand.Execute(null);

        Assert.Empty(GalleryStackCovers.Read(settings));
        Assert.Equal(Strings.SettingsLocalDataOnlyStackCoversCleared, viewModel.SettingsStatusText);
        Assert.True(viewModel.StatusUndo.IsAvailable);

        viewModel.StatusUndo.UndoCommand.Execute(null);

        Assert.Equal([cover], GalleryStackCovers.Read(settings).Keys);
        Assert.Equal(Strings.SettingsLocalDataRestored, viewModel.SettingsStatusText);
    }

    // V140-367: a reset that couldn't clear a store in use still says the stack covers went.
    [Fact]
    public void LocalStorageReset_ThatLeavesAStoreInUse_StillSaysTheStackCoversWent()
    {
        using var temp = TestDirectory.Create();
        var settings = new SettingsService(Path.Combine(temp.Path, "settings.db"));
        File.WriteAllText(Path.Combine(temp.Path, "catalog.db"), "catalog");
        var held = Path.Combine(temp.Path, "semantic-index.db");
        File.WriteAllText(held, "semantic");
        var cover = Path.Combine(temp.Path, "b.jpg");
        GalleryStackCovers.Choose(settings, [Path.Combine(temp.Path, "a.jpg"), cover], cover);
        var viewModel = new SettingsViewModel(settings, new LocalDataStoreRegistry(() => temp.Path));

        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Read))
            viewModel.ClearDerivedDataCommand.Execute(null);

        Assert.Empty(GalleryStackCovers.Read(settings));
        Assert.Equal(SettingsViewModel.SettingsStatusToneKind.Warning, viewModel.SettingsStatusTone);
        var partial = Strings.Get("SettingsLocalDataQuarantinedPartialWithStackCoversFormat_One");
        Assert.StartsWith(partial[..partial.IndexOf("{0}", StringComparison.Ordinal)] + "1 ", viewModel.SettingsStatusText, StringComparison.Ordinal);
        Assert.Contains("gallery stack covers", viewModel.SettingsStatusText, StringComparison.Ordinal);

        viewModel.StatusUndo.UndoCommand.Execute(null);

        Assert.Equal([cover], GalleryStackCovers.Read(settings).Keys);
    }

    [Fact]
    public void SettingsTransfer_PreviewsAppliesAndRefreshesPortableState()
    {
        using var temp = TestDirectory.Create();
        var source = new SettingsService(Path.Combine(temp.Path, "source.db"));
        source.SetString(Keys.ThemeMode, "latte");
        source.SetBool(Keys.AccessibilityReduceMotion, true);
        source.SetHotkey(CommandIds.Open, "O", "Control, Shift");
        var exportPath = Path.Combine(temp.Path, "images-settings.json");
        var sourceViewModel = new SettingsViewModel(source);

        sourceViewModel.ExportPortableSettings(exportPath);

        Assert.True(File.Exists(exportPath));
        Assert.Equal(SettingsViewModel.SettingsStatusToneKind.Success, sourceViewModel.SettingsStatusTone);

        var destination = new SettingsService(Path.Combine(temp.Path, "destination.db"));
        destination.SetBool(Keys.UpdateCheckEnabled, true);
        destination.SetString(Keys.LastImagePath, @"C:\Private\unchanged.jpg");
        var destinationViewModel = new SettingsViewModel(destination);
        var preview = destinationViewModel.PreviewPortableSettingsImport(exportPath);

        Assert.NotNull(preview);
        Assert.Contains("2 portable settings", SettingsViewModel.BuildPortableSettingsImportStatus(preview), StringComparison.Ordinal);

        destinationViewModel.ApplyPortableSettingsImport(preview);

        Assert.Equal("latte", destinationViewModel.SelectedTheme.Key);
        Assert.True(destinationViewModel.ReduceMotion);
        Assert.Contains(destinationViewModel.ShortcutRows,
            row => row.Id == CommandIds.Open && row.ShortcutText == "Ctrl+Shift+O");
        Assert.True(destination.GetBool(Keys.UpdateCheckEnabled, false));
        Assert.Equal(@"C:\Private\unchanged.jpg", destination.GetString(Keys.LastImagePath));
        Assert.Equal(SettingsViewModel.SettingsStatusToneKind.Success, destinationViewModel.SettingsStatusTone);
        Assert.Contains("2 portable settings", destinationViewModel.SettingsStatusText, StringComparison.Ordinal);
        Assert.True(destinationViewModel.StatusUndo.IsAvailable);

        destinationViewModel.StatusUndo.UndoCommand.Execute(null);

        Assert.Equal("dark", destinationViewModel.SelectedTheme.Key);
        Assert.Null(destination.GetString(Keys.AccessibilityReduceMotion));
        Assert.Equal(!System.Windows.SystemParameters.ClientAreaAnimation, destinationViewModel.ReduceMotion);
        Assert.Null(destination.GetString(Keys.ThemeMode));
        Assert.Null(destination.GetHotkey(CommandIds.Open));
        Assert.Contains(destinationViewModel.ShortcutRows,
            row => row.Id == CommandIds.Open && row.ShortcutText == "Ctrl+O");
        Assert.Equal(Strings.SettingsTransferImportUndone, destinationViewModel.SettingsStatusText);
    }

    [Fact]
    public void SettingsTransfer_UndoPutsBackValuesThatWereThereBefore()
    {
        using var temp = TestDirectory.Create();
        var source = new SettingsService(Path.Combine(temp.Path, "source.db"));
        source.SetString(Keys.ThemeMode, "latte");
        var exportPath = Path.Combine(temp.Path, "images-settings.json");
        new SettingsViewModel(source).ExportPortableSettings(exportPath);

        var destination = new SettingsService(Path.Combine(temp.Path, "destination.db"));
        destination.SetString(Keys.ThemeMode, "high-contrast");
        destination.SetHotkey(CommandIds.Open, "O", "Control, Shift");
        var viewModel = new SettingsViewModel(destination);
        viewModel.ApplyPortableSettingsImport(viewModel.PreviewPortableSettingsImport(exportPath)!);
        Assert.Equal("latte", destination.GetString(Keys.ThemeMode));

        viewModel.StatusUndo.UndoCommand.Execute(null);

        Assert.Equal("high-contrast", destination.GetString(Keys.ThemeMode));
        Assert.Equal("O", destination.GetHotkey(CommandIds.Open)?.Key);
    }

    [Fact]
    public void ClearRecoveryLog_KeepsWhatCanStillBeUndoneAndUndoBringsBackEveryEntry()
    {
        using var temp = TestDirectory.Create();
        var log = RecoveryLogWithFourEntries(temp, out var recovery, out var restorable, out var backups);
        var viewModel = new SettingsViewModel(new SettingsService(Path.Combine(temp.Path, "settings.db")), recovery: recovery);

        viewModel.ClearRecoveryLogCommand.Execute(null);

        Assert.Equal(restorable.Order(), log.ListRecent().Select(record => record.Id).Order());
        Assert.Equal(Strings.FormatPlural("SettingsRecoveryLogClearedKeptFormat", 2), viewModel.SettingsStatusText);
        Assert.True(viewModel.StatusUndo.IsAvailable);

        viewModel.StatusUndo.UndoCommand.Execute(null);

        Assert.Equal(4, log.ListRecent().Count);
        Assert.Equal(Strings.SettingsRecoveryLogRestored, viewModel.SettingsStatusText);
        Assert.False(viewModel.StatusUndo.IsAvailable);
        Assert.All(backups, path => Assert.True(File.Exists(path), path));
    }

    // V140-285: removing a watch folder offers Undo, which puts the rule back where it was.
    [Fact]
    public void RemoveWatchFolder_OffersUndoThatPutsTheRuleBackInItsPlace()
    {
        using var temp = TestDirectory.Create();
        var settings = new SettingsService(Path.Combine(temp.Path, "settings.db"));
        var first = new WatchFolderRule(Path.Combine(temp.Path, "first"), Path.Combine(temp.Path, "preset.json"), Path.Combine(temp.Path, "out1"));
        var second = new WatchFolderRule(Path.Combine(temp.Path, "second"), Path.Combine(temp.Path, "preset.json"), Path.Combine(temp.Path, "out2"));
        settings.SetString(Keys.WatchFolders, WatchFolderRule.SerializeList([first, second]));
        var viewModel = new SettingsViewModel(settings);

        viewModel.RemoveWatchFolderCommand.Execute(viewModel.WatchFolders[0]);
        Assert.Equal([second], WatchFolderRule.ParseList(settings.GetString(Keys.WatchFolders)));
        Assert.True(viewModel.StatusUndo.IsAvailable);

        viewModel.StatusUndo.UndoCommand.Execute(null);

        Assert.Equal([first, second], viewModel.WatchFolders.Select(row => row.Rule));
        Assert.Equal([first, second], WatchFolderRule.ParseList(settings.GetString(Keys.WatchFolders)));
        Assert.Equal(Strings.Format(nameof(Strings.SettingsWatchFolderRestoredFormat), first.Folder), viewModel.SettingsStatusText);
    }

    // V140-285: Clear logs says how many log files it couldn't delete instead of claiming they all went.
    [Fact]
    public void ClearLogs_SaysHowManyFilesItCouldNotDelete()
    {
        using var temp = TestDirectory.Create();
        var logs = Directory.CreateDirectory(Path.Combine(temp.Path, "Logs")).FullName;
        File.WriteAllText(Path.Combine(logs, "images-20261201.log"), "old");
        var held = Path.Combine(logs, "images-20261202.log");
        File.WriteAllText(held, "in use");
        var viewModel = new SettingsViewModel(new SettingsService(Path.Combine(temp.Path, "settings.db")));

        using (new FileStream(held, FileMode.Open, FileAccess.Read, FileShare.Read))
            viewModel.ClearLogsIn(logs);

        Assert.Equal([held], Directory.GetFiles(logs));
        Assert.Equal(Strings.FormatPlural("SettingsLogsClearedPartialFormat", 1), viewModel.SettingsStatusText);
        Assert.Equal(SettingsViewModel.SettingsStatusToneKind.Warning, viewModel.SettingsStatusTone);
    }

    [Fact]
    public void ClearRecoveryLog_WhenTheUndoOfferEnds_ClearsForGoodAndNeverDeletesABackup()
    {
        using var temp = TestDirectory.Create();
        var log = RecoveryLogWithFourEntries(temp, out var recovery, out var restorable, out var backups);
        var viewModel = new SettingsViewModel(new SettingsService(Path.Combine(temp.Path, "settings.db")), recovery: recovery);

        viewModel.ClearRecoveryLogCommand.Execute(null);
        viewModel.StatusUndo.Expire();

        Assert.False(viewModel.StatusUndo.IsAvailable);
        Assert.Equal(restorable.Order(), log.ListRecent().Select(record => record.Id).Order());
        Assert.Equal(["recovery-log.jsonl"], Directory.GetFiles(Path.Combine(temp.Path, "recovery")).Select(Path.GetFileName));
        Assert.All(backups, path => Assert.True(File.Exists(path), path));
    }

    /// <summary>
    /// A quarantined file and a kept backup that can still be put back, plus a restored record and one
    /// whose quarantined file is gone.
    /// </summary>
    private static RecoveryCenterService RecoveryLogWithFourEntries(
        TestDirectory temp,
        out RecoveryCenterService recovery,
        out string[] restorable,
        out string[] backups)
    {
        var root = Path.Combine(temp.Path, "recovery");
        recovery = new RecoveryCenterService(() => root);
        Directory.CreateDirectory(Path.Combine(temp.Path, "quarantine"));
        Directory.CreateDirectory(Path.Combine(temp.Path, "backups"));
        var quarantined = temp.WriteFile(Path.Combine("quarantine", "kept.jpg"), "kept");
        var backup = temp.WriteFile(Path.Combine("backups", "photo.jpg"), "before");
        var putBack = temp.WriteFile(Path.Combine("quarantine", "put-back.jpg"), "put back");
        var keptRecord = recovery.RecordQuarantine(Path.Combine(temp.Path, "kept.jpg"), quarantined, "Quarantine", "Moved.");
        var backupRecord = recovery.RecordWriteback(Path.Combine(temp.Path, "photo.jpg"), "Rotate", "Rotated.", backup);
        var restored = recovery.RecordQuarantine(Path.Combine(temp.Path, "put-back.jpg"), putBack, "Quarantine", "Moved.");
        Assert.Equal(RecoveryRestoreStatus.Restored, recovery.Restore(restored.Id).Status);
        recovery.RecordQuarantine(Path.Combine(temp.Path, "gone.jpg"), Path.Combine(temp.Path, "quarantine", "gone.jpg"), "Quarantine", "Moved.");
        restorable = [keptRecord.Id, backupRecord.Id];
        backups = [quarantined, backup, Path.Combine(temp.Path, "put-back.jpg")];
        return new RecoveryCenterService(() => root);
    }
}
