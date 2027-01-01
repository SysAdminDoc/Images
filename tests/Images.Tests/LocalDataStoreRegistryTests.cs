using System.IO;
using Images.Services;

namespace Images.Tests;

public sealed class LocalDataStoreRegistryTests
{
    [Fact]
    public void Definitions_CoverEveryCurrentAppLocalStore()
    {
        var paths = LocalDataStoreRegistry.Definitions
            .Select(definition => definition.RelativePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        string[] required =
        [
            "catalog.db", "semantic-index.db", "thumbs", "tiles", "models", "diagnostics",
            "Logs", "recovery", "network-egress.jsonl", "wallpaper", "email-drafts",
            "keyword-sets.json", "writeback-backups", "quarantine", "clipboard",
            "animation-frames", "motion-video", "share", "settings.db", "update-check.json", "plugins", "plugin-runs", "scripts", "script-runs"
        ];

        Assert.All(required, path => Assert.Contains(path, paths));
        Assert.Equal(LocalDataStoreRegistry.Definitions.Count, paths.Count);
    }

    // A store added to the registry without a row in the privacy policy's file table leaves users
    // unable to find out what the folder holds or whether a privacy reset clears it.
    [Fact]
    public void PrivacyPolicy_ListsEveryStoreInItsFileTable()
    {
        var policy = File.ReadAllText(Path.Combine(InstallerScript.RepositoryRoot(), "docs", "privacy-policy.md"));
        var start = policy.IndexOf("## Files written to disk", StringComparison.Ordinal);
        Assert.True(start >= 0, "docs/privacy-policy.md has no \"Files written to disk\" section.");
        var end = policy.IndexOf("\n## ", start + 1, StringComparison.Ordinal);
        var table = end < 0 ? policy[start..] : policy[start..end];

        var missing = LocalDataStoreRegistry.Definitions
            .Select(definition => definition.RelativePath.Replace('\\', '/'))
            .Where(path => !table.Contains($"| `{path}` |", StringComparison.Ordinal) && !table.Contains($"| `{path}/` |", StringComparison.Ordinal))
            .ToArray();

        Assert.True(missing.Length == 0, "Not in the privacy policy's file table: " + string.Join(", ", missing));
    }

    [Fact]
    public void GetSnapshots_ReportsRealSemanticIndexFileAndStoreMetadata()
    {
        using var temp = TestDirectory.Create();
        var semanticPath = temp.WriteFile("semantic-index.db", "semantic payload");
        var registry = new LocalDataStoreRegistry(() => temp.Path);

        var semantic = Assert.Single(registry.GetSnapshots(), snapshot =>
            snapshot.Definition.Id == "semantic-index");

        Assert.Equal(semanticPath, semantic.FullPath);
        Assert.True(semantic.Exists);
        Assert.Equal(new FileInfo(semanticPath).Length, semantic.SizeBytes);
        Assert.True(semantic.Definition.Rebuildable);
        Assert.Equal(LocalDataClearAction.ClearOnPrivacyReset, semantic.Definition.ClearAction);
    }

    // V140-206: upgrade copies and set-aside catalogs hold the same paths and places as the
    // catalog itself. The list counts them and a privacy reset takes them too.
    [Fact]
    public void StoreSizeAndPrivacyReset_IncludeBackupsAndSetAsideCopies()
    {
        using var temp = TestDirectory.Create();
        File.WriteAllText(Path.Combine(temp.Path, "catalog.db"), "1234");
        File.WriteAllText(Path.Combine(temp.Path, "catalog.db-wal"), "12");
        File.WriteAllText(Path.Combine(temp.Path, "catalog.db.bak.v4-5"), "12345678");
        File.WriteAllText(Path.Combine(temp.Path, "catalog.db.set-aside-20261225-010101"), "123");
        File.WriteAllText(Path.Combine(temp.Path, "settings.db"), "12");
        File.WriteAllText(Path.Combine(temp.Path, "settings.db.corrupt-20261225-010101"), "123456");
        File.WriteAllText(Path.Combine(temp.Path, "catalog.dbx"), "not ours");
        var registry = new LocalDataStoreRegistry(() => temp.Path);

        var snapshots = registry.GetSnapshots();
        Assert.Equal(17, snapshots.Single(item => item.Definition.Id == "catalog").SizeBytes);
        Assert.Equal(8, snapshots.Single(item => item.Definition.Id == "settings").SizeBytes);

        var result = registry.QuarantinePrivacyResetStores();

        Assert.True(result.Succeeded);
        Assert.Equal(["catalog.dbx"], Directory.GetFiles(temp.Path, "catalog.db*").Select(Path.GetFileName));
        Assert.True(File.Exists(Path.Combine(temp.Path, "settings.db.corrupt-20261225-010101")));
        Assert.True(File.Exists(Path.Combine(result.BatchDirectory!, "catalog.db.bak.v4-5")));
    }

    [Fact]
    public void QuarantinePrivacyResetStores_MovesRegisteredTargetsAsideAndRestoreQuarantinedPutsThemBack()
    {
        using var temp = TestDirectory.Create();
        foreach (var definition in LocalDataStoreRegistry.Definitions)
        {
            var path = Path.Combine(temp.Path, definition.RelativePath);
            if (definition.IsDirectory)
            {
                Directory.CreateDirectory(path);
                File.WriteAllText(Path.Combine(path, "payload.bin"), definition.Id);
            }
            else
            {
                File.WriteAllText(path, definition.Id);
                if (definition.Id is "catalog" or "semantic-index")
                    File.WriteAllText(path + "-wal", "sqlite wal");
            }
        }
        var registry = new LocalDataStoreRegistry(() => temp.Path);

        var result = registry.QuarantinePrivacyResetStores();

        Assert.True(result.Succeeded);
        Assert.NotEqual(0, result.ClearedStores);
        Assert.NotNull(result.BatchDirectory);
        Assert.StartsWith(Path.Combine(temp.Path, "quarantine"), result.BatchDirectory, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(Path.Combine(result.BatchDirectory, "catalog.db")));
        Assert.True(File.Exists(Path.Combine(result.BatchDirectory, "catalog.db-wal")));
        foreach (var definition in LocalDataStoreRegistry.Definitions)
        {
            var path = Path.Combine(temp.Path, definition.RelativePath);
            if (definition.ClearAction == LocalDataClearAction.ClearOnPrivacyReset)
            {
                Assert.False(File.Exists(path), definition.Id);
                Assert.False(Directory.Exists(path), definition.Id);
                Assert.False(File.Exists(path + "-wal"), definition.Id + " wal");
            }
            else
            {
                Assert.True(File.Exists(path) || Directory.Exists(path), definition.Id);
            }
        }

        Assert.True(Directory.Exists(Path.Combine(temp.Path, "models")));
        Assert.True(Directory.Exists(Path.Combine(temp.Path, "writeback-backups")));
        Assert.True(Directory.Exists(Path.Combine(temp.Path, "quarantine")));

        var restore = registry.RestoreQuarantined(result);

        Assert.True(restore.Succeeded);
        foreach (var definition in LocalDataStoreRegistry.Definitions)
        {
            var path = Path.Combine(temp.Path, definition.RelativePath);
            var payload = definition.IsDirectory ? Path.Combine(path, "payload.bin") : path;
            Assert.Equal(definition.Id, File.ReadAllText(payload));
        }

        Assert.Equal("sqlite wal", File.ReadAllText(Path.Combine(temp.Path, "catalog.db-wal")));
        Assert.False(Directory.Exists(result.BatchDirectory));
    }

    [Fact]
    public void RestoreQuarantined_KeepsWhatImagesMadeAgainAndLeavesTheRestInQuarantine()
    {
        using var temp = TestDirectory.Create();
        var catalog = temp.WriteFile("catalog.db", "old catalog");
        var registry = new LocalDataStoreRegistry(() => temp.Path);
        var result = registry.QuarantinePrivacyResetStores();
        File.WriteAllText(catalog, "new catalog");

        var restore = registry.RestoreQuarantined(result);

        Assert.False(restore.Succeeded);
        Assert.Equal("new catalog", File.ReadAllText(catalog));
        Assert.Equal("old catalog", File.ReadAllText(Path.Combine(result.BatchDirectory!, "catalog.db")));
    }

    // V140-256: a reset's copy waits in the quarantine for the Undo window, then the next start
    // deletes it. Duplicate cleanup's originals share the quarantine and are never pruned.
    [Fact]
    public void PruneExpiredPrivacyResets_DeletesAResetOnlyAfterSevenDaysAndNeverDuplicateCleanupOriginals()
    {
        using var temp = TestDirectory.Create();
        temp.WriteFile("catalog.db", "catalog");
        Directory.CreateDirectory(Path.Combine(temp.Path, "share", "copy"));
        temp.WriteFile(Path.Combine("share", "copy", "photo.jpg"), "copy without location");
        var now = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        var registry = new LocalDataStoreRegistry(() => temp.Path, () => now);
        var reset = registry.QuarantinePrivacyResetStores();
        Assert.True(reset.Succeeded);
        Assert.True(File.Exists(Path.Combine(reset.BatchDirectory!, "share", "copy", "photo.jpg")));
        File.SetAttributes(Path.Combine(reset.BatchDirectory!, "catalog.db"), FileAttributes.ReadOnly);
        var cleanup = new DuplicateCleanupService(() => Path.Combine(temp.Path, "quarantine")).CreateBatchDirectory()!;
        File.WriteAllText(Path.Combine(cleanup, "original.jpg"), "duplicate cleanup original");

        now = now.AddDays(6).AddHours(23);
        Assert.Equal(0, registry.PruneExpiredPrivacyResets());
        Assert.True(File.Exists(Path.Combine(reset.BatchDirectory!, "catalog.db")));

        now = now.AddHours(1);
        Assert.Equal(1, registry.PruneExpiredPrivacyResets());
        Assert.False(Directory.Exists(reset.BatchDirectory));
        Assert.Equal("duplicate cleanup original", File.ReadAllText(Path.Combine(cleanup, "original.jpg")));

        now = now.AddDays(30);
        Assert.Equal(0, registry.PruneExpiredPrivacyResets());
        Assert.True(File.Exists(Path.Combine(cleanup, "original.jpg")));
    }

    // V140-298: a reset folder made before the marker existed is still pruned once it's 7 days old,
    // judged by its manifest and aged by the folder's creation time.
    [Fact]
    public void PruneExpiredPrivacyResets_DeletesAnUnmarkedResetFolderOlderThanSevenDays()
    {
        using var temp = TestDirectory.Create();
        var now = new DateTimeOffset(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);
        var registry = new LocalDataStoreRegistry(() => temp.Path, () => now);
        var old = UnmarkedReset(temp, registry, "catalog");
        var recent = UnmarkedReset(temp, registry, "catalog-again");
        Directory.SetCreationTimeUtc(old, now.UtcDateTime.AddDays(-8));
        Directory.SetCreationTimeUtc(recent, now.UtcDateTime.AddDays(-6));

        Assert.Equal(1, registry.PruneExpiredPrivacyResets());

        Assert.False(Directory.Exists(old));
        Assert.True(File.Exists(Path.Combine(recent, "catalog.db")));
    }

    // V140-298: duplicate cleanup's originals are never pruned, however old their folder is, even
    // when the picture lay directly in the app-data folder the way a reset's stores do.
    [Fact]
    public void PruneExpiredPrivacyResets_KeepsAnUnmarkedDuplicateCleanupFolderAtAnyAge()
    {
        using var temp = TestDirectory.Create();
        var pictures = Directory.CreateDirectory(Path.Combine(temp.Path, "pictures")).FullName;
        var appData = Directory.CreateDirectory(Path.Combine(temp.Path, "appdata")).FullName;
        var outside = Path.Combine(pictures, "beach.jpg");
        var inside = Path.Combine(appData, "beach copy.jpg");
        File.WriteAllText(outside, "duplicate one");
        File.WriteAllText(inside, "duplicate two");
        var cleanup = new DuplicateCleanupService(() => Path.Combine(appData, "quarantine")).Quarantine([outside, inside]);
        Assert.Equal(2, cleanup.Moved.Count);
        var batch = cleanup.BatchDirectory!;
        Directory.SetCreationTimeUtc(batch, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var now = new DateTimeOffset(2026, 12, 20, 9, 0, 0, TimeSpan.Zero);
        var registry = new LocalDataStoreRegistry(() => appData, () => now);

        Assert.Equal(0, registry.PruneExpiredPrivacyResets());
        now = now.AddYears(5);
        Assert.Equal(0, registry.PruneExpiredPrivacyResets());

        Assert.Equal("duplicate one", File.ReadAllText(Path.Combine(batch, "beach.jpg")));
        Assert.Equal("duplicate two", File.ReadAllText(Path.Combine(batch, "beach copy.jpg")));
    }

    // A picture in the app-data folder named like a store or its companion file is still a picture.
    [Theory]
    [InlineData("settings.db.jpg")]
    [InlineData("catalog.db.jpg")]
    public void PruneExpiredPrivacyResets_KeepsADuplicateCleanupOfAPictureNamedLikeAStore(string name)
    {
        using var temp = TestDirectory.Create();
        var appData = Directory.CreateDirectory(Path.Combine(temp.Path, "appdata")).FullName;
        var picture = Path.Combine(appData, name);
        File.WriteAllText(picture, "the only copy");
        var cleanup = new DuplicateCleanupService(() => Path.Combine(appData, "quarantine")).Quarantine([picture]);
        var batch = cleanup.BatchDirectory!;
        Directory.SetCreationTimeUtc(batch, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        var registry = new LocalDataStoreRegistry(() => appData, () => new DateTimeOffset(2026, 12, 20, 9, 0, 0, TimeSpan.Zero));

        Assert.Equal(0, registry.PruneExpiredPrivacyResets());
        Assert.Equal("the only copy", File.ReadAllText(Path.Combine(batch, name)));
    }

    // A reset folder as the release before the marker left it: the reset's own moves and manifest, no marker.
    private static string UnmarkedReset(TestDirectory temp, LocalDataStoreRegistry registry, string catalogText)
    {
        temp.WriteFile("catalog.db", catalogText);
        Directory.CreateDirectory(Path.Combine(temp.Path, "thumbs"));
        temp.WriteFile(Path.Combine("thumbs", "a.jpg"), "thumb");
        var reset = registry.QuarantinePrivacyResetStores();
        Assert.True(reset.Succeeded);
        var batch = reset.BatchDirectory!;
        File.Delete(Path.Combine(batch, "privacy-reset.txt"));
        Assert.True(File.Exists(Path.Combine(batch, "manifest.tsv")));
        return batch;
    }

    [Fact]
    public void RestoreQuarantined_WithinTheUndoWindow_LeavesNothingForPruning()
    {
        using var temp = TestDirectory.Create();
        temp.WriteFile("catalog.db", "catalog");
        var now = new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);
        var registry = new LocalDataStoreRegistry(() => temp.Path, () => now);
        var reset = registry.QuarantinePrivacyResetStores();

        Assert.True(registry.RestoreQuarantined(reset).Succeeded);

        Assert.False(Directory.Exists(reset.BatchDirectory));
        now = now.AddDays(8);
        Assert.Equal(0, registry.PruneExpiredPrivacyResets());
        Assert.Equal("catalog", File.ReadAllText(Path.Combine(temp.Path, "catalog.db")));
    }

    [Fact]
    public void SystemInfo_ListsTheShareFolder()
    {
        Assert.Contains("- Share copies:", CliReport.BuildSystemInfo(), StringComparison.Ordinal);
    }

    [Fact]
    public void QuarantinePrivacyResetStores_WithNothingToClear_CreatesNoBatch()
    {
        using var temp = TestDirectory.Create();
        var registry = new LocalDataStoreRegistry(() => temp.Path);

        var result = registry.QuarantinePrivacyResetStores();

        Assert.Null(result.BatchDirectory);
        Assert.Empty(result.Moved);
        Assert.False(Directory.Exists(Path.Combine(temp.Path, "quarantine")));
    }

    [Fact]
    public void PrivacyMetadata_CoversEveryRegisteredStoreAndLocalModelBehavior()
    {
        foreach (var definition in LocalDataStoreRegistry.Definitions)
        {
            Assert.False(string.IsNullOrWhiteSpace(definition.RelativePath), definition.Id);
            Assert.False(string.IsNullOrWhiteSpace(definition.Purpose), definition.Id);
            Assert.True(Enum.IsDefined(definition.Sensitivity), definition.Id);
            Assert.True(Enum.IsDefined(definition.ClearAction), definition.Id);
        }

        var models = Assert.Single(LocalDataStoreRegistry.Definitions, definition => definition.Id == "models");
        Assert.Equal(LocalDataSensitivity.LocalModel, models.Sensitivity);
        Assert.Equal(LocalDataClearAction.UserManaged, models.ClearAction);
        Assert.Contains("imported", models.Purpose, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void QuarantinePrivacyResetStores_NeverTouchesTheTagGraph()
    {
        using var temp = TestDirectory.Create();
        var tagGraph = temp.WriteFile("tag-graph.json", "{}");
        temp.WriteFile("catalog.db", "catalog");
        var registry = new LocalDataStoreRegistry(() => temp.Path);

        var result = registry.QuarantinePrivacyResetStores();

        Assert.True(File.Exists(tagGraph));
        Assert.DoesNotContain(result.Moved, moved => moved.SourcePath.EndsWith("tag-graph.json", StringComparison.OrdinalIgnoreCase));
    }
}
