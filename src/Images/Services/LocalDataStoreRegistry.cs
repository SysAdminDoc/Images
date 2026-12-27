using System.Globalization;
using System.IO;
using System.Security;
using System.Text;

namespace Images.Services;

public enum LocalDataSensitivity
{
    PreferencesAndHistory,
    DerivedImageData,
    Diagnostics,
    UserContent,
    LocalModel,
    ServiceMetadata,
}

public enum LocalDataClearAction
{
    Preserve,
    ClearOnPrivacyReset,
    UserManaged,
}

public sealed record LocalDataStoreDefinition(
    string Id,
    string DisplayName,
    string RelativePath,
    bool IsDirectory,
    LocalDataSensitivity Sensitivity,
    bool Rebuildable,
    LocalDataClearAction ClearAction,
    string Purpose);

public sealed record LocalDataStoreSnapshot(
    LocalDataStoreDefinition Definition,
    string? FullPath,
    bool Exists,
    long SizeBytes);

/// <summary>
/// What <see cref="LocalDataStoreRegistry.QuarantinePrivacyResetStores"/> moved into its quarantine
/// folder, so <see cref="LocalDataStoreRegistry.RestoreQuarantined"/> can put it back.
/// </summary>
public sealed record LocalDataQuarantineResult(
    string? BatchDirectory,
    IReadOnlyList<DuplicateCleanupMoveResult> Moved,
    int ClearedStores,
    long ClearedBytes,
    IReadOnlyList<string> FailedStoreIds)
{
    public bool Succeeded => FailedStoreIds.Count == 0;
}

public sealed record LocalDataRestoreResult(int RestoredCount, int FailedCount)
{
    public bool Succeeded => FailedCount == 0;
}

/// <summary>
/// Authoritative inventory of every file or directory Images owns beneath its app-data root.
/// Settings, CLI diagnostics, support bundles, privacy docs, and reset behavior all consume this
/// list so new persistence cannot be added to one surface and omitted from the others.
/// </summary>
public sealed class LocalDataStoreRegistry
{
    public const string TagGraphId = "tag-graph";

    public static IReadOnlyList<LocalDataStoreDefinition> Definitions { get; } =
    [
        File("settings", "Settings and history", "settings.db", LocalDataSensitivity.PreferencesAndHistory, false, LocalDataClearAction.Preserve, "Preferences, window state, recent paths, shortcuts, and archive progress."),
        File("catalog", "Catalog", "catalog.db", LocalDataSensitivity.DerivedImageData, true, LocalDataClearAction.ClearOnPrivacyReset, "Rebuildable folder catalog, extracted image metadata and text read from photos."),
        File("semantic-index", "Semantic index", "semantic-index.db", LocalDataSensitivity.DerivedImageData, true, LocalDataClearAction.ClearOnPrivacyReset, "Rebuildable local CLIP embeddings and source-path index."),
        File(TagGraphId, "Tag graph", "tag-graph.json", LocalDataSensitivity.UserContent, false, LocalDataClearAction.Preserve, "User-authored tag aliases and parent tags."),
        File("smart-collections", "Smart collections", "smart-collections.json", LocalDataSensitivity.UserContent, false, LocalDataClearAction.Preserve, "User-authored saved collection rules."),
        File("keyword-sets", "Keyword sets", "keyword-sets.json", LocalDataSensitivity.UserContent, false, LocalDataClearAction.Preserve, "User-authored reusable keyword sets."),
        File("metadata-templates", "Metadata templates", "metadata-templates.json", LocalDataSensitivity.UserContent, false, LocalDataClearAction.Preserve, "User-authored creator, copyright and contact templates."),
        File("update-check", "Update-check state", "update-check.json", LocalDataSensitivity.ServiceMetadata, true, LocalDataClearAction.ClearOnPrivacyReset, "Last update check time and latest known release tag."),
        File("network-activity", "Network activity", "network-egress.jsonl", LocalDataSensitivity.Diagnostics, true, LocalDataClearAction.ClearOnPrivacyReset, "Local audit log of update-check requests."),
        File("watch-folders-ledger", "Watch folder ledger", "watch-folders-ledger.txt", LocalDataSensitivity.ServiceMetadata, true, LocalDataClearAction.ClearOnPrivacyReset, "Files the watch folders already handled, so a restart doesn't redo them."),
        File("crash-log", "Crash log", "crash.log", LocalDataSensitivity.Diagnostics, true, LocalDataClearAction.ClearOnPrivacyReset, "Plain-text fatal exception details."),
        Directory("thumbnails", "Thumbnail cache", "thumbs", LocalDataSensitivity.DerivedImageData, true, LocalDataClearAction.ClearOnPrivacyReset, "Rebuildable image thumbnails."),
        Directory("tiles", "Tile cache", "tiles", LocalDataSensitivity.DerivedImageData, true, LocalDataClearAction.ClearOnPrivacyReset, "Rebuildable pyramids for very large images."),
        Directory("oiio", "OpenImageIO conversions", "oiio", LocalDataSensitivity.DerivedImageData, true, LocalDataClearAction.ClearOnPrivacyReset, "TIFF copies oiiotool made of DPX, Cineon and multi-part EXR files, pruned after 7 days."),
        Directory("bioformats", "Microscopy conversions", "bioformats", LocalDataSensitivity.DerivedImageData, true, LocalDataClearAction.ClearOnPrivacyReset, "OME-TIFF copies Bio-Formats made of microscopy files, pruned after 7 days."),
        Directory("models", "Local models", "models", LocalDataSensitivity.LocalModel, false, LocalDataClearAction.UserManaged, "Models explicitly imported by the user and their manifest."),
        Directory("plugins", "Plugins", "plugins", LocalDataSensitivity.UserContent, false, LocalDataClearAction.UserManaged, "Plugin folders the user copied in; each stays off until turned on in Settings."),
        Directory("plugin-runs", "Plugin run copies", "plugin-runs", LocalDataSensitivity.DerivedImageData, true, LocalDataClearAction.ClearOnPrivacyReset, "Temporary picture copies handed to export actions while they run."),
        Directory("filter-results", "Filter results", "filter-results", LocalDataSensitivity.DerivedImageData, false, LocalDataClearAction.Preserve, "Pictures 8BF and G'MIC filters made, which edit histories point at; removing one drops that step from its picture."),
        Directory("gmic", "G'MIC program copy", "gmic", LocalDataSensitivity.ServiceMetadata, true, LocalDataClearAction.ClearOnPrivacyReset, "A copy of the gmic.exe you picked and the DLLs beside it, made again on the next run."),
        Directory("hugin-runs", "Hugin run copies", "hugin-runs", LocalDataSensitivity.DerivedImageData, true, LocalDataClearAction.ClearOnPrivacyReset, "Temporary photo copies and in-between files while Hugin stitches or merges them."),
        Directory("gmic-runs", "G'MIC run copies", "gmic-runs", LocalDataSensitivity.DerivedImageData, true, LocalDataClearAction.ClearOnPrivacyReset, "Temporary picture copies handed to G'MIC while a filter runs."),
        Directory("scripts", "Scripts", "scripts", LocalDataSensitivity.UserContent, false, LocalDataClearAction.UserManaged, "C# scripts the user wrote or copied in; each stays off until turned on in Settings."),
        Directory("script-runs", "Script run copies", "script-runs", LocalDataSensitivity.DerivedImageData, true, LocalDataClearAction.ClearOnPrivacyReset, "Temporary picture copies and pixels handed to scripts while they run."),
        Directory("diagnostics", "Support bundles", "diagnostics", LocalDataSensitivity.Diagnostics, false, LocalDataClearAction.ClearOnPrivacyReset, "User-requested support bundle ZIP files."),
        Directory("logs", "Logs and crash dumps", "Logs", LocalDataSensitivity.Diagnostics, true, LocalDataClearAction.ClearOnPrivacyReset, "Rolling structured logs and local crash dumps."),
        Directory("recovery", "Recovery records", "recovery", LocalDataSensitivity.PreferencesAndHistory, false, LocalDataClearAction.ClearOnPrivacyReset, "Recovery Center operation history."),
        Directory("wallpaper", "Wallpaper copy", "wallpaper", LocalDataSensitivity.UserContent, false, LocalDataClearAction.Preserve, "Stable copy selected for the Windows wallpaper."),
        Directory("email-drafts", "Email drafts", "email-drafts", LocalDataSensitivity.UserContent, false, LocalDataClearAction.Preserve, "User-requested unsent MIME drafts with attachments."),
        Directory("writeback-backups", "Writeback backups", "writeback-backups", LocalDataSensitivity.UserContent, false, LocalDataClearAction.Preserve, "Safety copies created before metadata writeback."),
        Directory("quarantine", "Quarantine", "quarantine", LocalDataSensitivity.UserContent, false, LocalDataClearAction.Preserve, "Original files moved by duplicate cleanup or health repair."),
        Directory("clipboard", "Clipboard imports", "clipboard", LocalDataSensitivity.DerivedImageData, true, LocalDataClearAction.ClearOnPrivacyReset, "Temporary images materialized from the clipboard."),
        Directory("animation-frames", "Animation frame previews", "animation-frames", LocalDataSensitivity.DerivedImageData, true, LocalDataClearAction.ClearOnPrivacyReset, "Temporary exported animation frames."),
        Directory("motion-video", "Motion-photo video", "motion-video", LocalDataSensitivity.DerivedImageData, true, LocalDataClearAction.ClearOnPrivacyReset, "Temporary extracted embedded videos."),
        Directory("share", "Share copies", "share", LocalDataSensitivity.DerivedImageData, true, LocalDataClearAction.ClearOnPrivacyReset, "Copies with the location taken out, handed to the Windows share sheet and pruned after 7 days."),
        Directory("c2patool", "C2PA runtime settings", "c2patool", LocalDataSensitivity.ServiceMetadata, true, LocalDataClearAction.ClearOnPrivacyReset, "Generated no-network settings for the optional C2PA tool."),
    ];

    /// <summary>How long a privacy reset's folder stays in the quarantine before the next start deletes it.</summary>
    public static readonly TimeSpan PrivacyResetUndoWindow = TimeSpan.FromDays(7);

    // Only a reset's own folder carries this, holding the time of the reset, so pruning never
    // touches the originals duplicate cleanup put in the same quarantine.
    internal const string PrivacyResetMarkerFileName = "privacy-reset.txt";

    private readonly Func<string?> _getRoot;
    private readonly Func<DateTimeOffset> _clock;

    public LocalDataStoreRegistry(Func<string?>? getRoot = null, Func<DateTimeOffset>? clock = null)
    {
        _getRoot = getRoot ?? (() => AppStorage.TryGetAppDirectory());
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
    }

    public IReadOnlyList<LocalDataStoreSnapshot> GetSnapshots()
    {
        var root = _getRoot();
        return Definitions.Select(definition => Snapshot(root, definition)).ToArray();
    }

    public string BuildReport(bool includePaths)
    {
        var sb = new StringBuilder();
        foreach (var snapshot in GetSnapshots())
        {
            var definition = snapshot.Definition;
            sb.Append(definition.DisplayName)
                .Append(": ")
                .Append(FormatBytes(snapshot.SizeBytes))
                .Append(" · ")
                .Append(definition.Sensitivity)
                .Append(" · ")
                .Append(definition.Rebuildable ? "rebuildable" : "preserved");
            if (includePaths && snapshot.FullPath is not null)
                sb.Append(" · ").Append(snapshot.FullPath);
            sb.AppendLine();
        }

        return sb.ToString();
    }

    /// <summary>
    /// Clears every store marked for the reset by moving it into a dated folder under the
    /// quarantine, the way duplicate cleanup does, so the reset can be undone. The folder is deleted
    /// on the first start after <see cref="PrivacyResetUndoWindow"/> (<see cref="PruneExpiredPrivacyResets"/>).
    /// Stores the user wrote, such as the tag graph, are never part of it. A file that is in use stays
    /// where it is.
    /// </summary>
    public LocalDataQuarantineResult QuarantinePrivacyResetStores()
    {
        var root = _getRoot();
        var targets = GetSnapshots()
            .Where(item => item.Definition.ClearAction == LocalDataClearAction.ClearOnPrivacyReset && item.Exists && item.FullPath is not null)
            .ToArray();
        if (string.IsNullOrWhiteSpace(root) || targets.Length == 0)
            return new LocalDataQuarantineResult(null, [], 0, 0, []);

        string? batch;
        try
        {
            batch = new DuplicateCleanupService(() => Path.Combine(root, QuarantineDefinition.RelativePath)).CreateBatchDirectory();
            if (batch is not null)
                System.IO.File.WriteAllText(Path.Combine(batch, PrivacyResetMarkerFileName), _clock().ToString("O", CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            batch = null;
        }

        if (batch is null)
            return new LocalDataQuarantineResult(null, [], 0, 0, targets.Select(item => item.Definition.Id).ToArray());

        var moved = new List<DuplicateCleanupMoveResult>();
        var failed = new List<DuplicateCleanupFailure>();
        var cleared = 0;
        long clearedBytes = 0;
        foreach (var snapshot in targets)
        {
            var paths = snapshot.Definition.IsDirectory
                ? [snapshot.FullPath!]
                : StoreFiles(snapshot.FullPath!);
            var error = paths.Select(path => MoveIntoBatch(root, path, batch, moved)).FirstOrDefault(message => message is not null);
            if (error is null)
            {
                cleared++;
                clearedBytes += snapshot.SizeBytes;
            }
            else
            {
                failed.Add(new DuplicateCleanupFailure(snapshot.FullPath!, error));
            }
        }

        DuplicateCleanupService.WriteManifest(batch, moved, failed);
        return new LocalDataQuarantineResult(
            batch,
            moved,
            cleared,
            clearedBytes,
            targets.Where(item => failed.Any(failure => failure.Path == item.FullPath)).Select(item => item.Definition.Id).ToArray());
    }

    /// <summary>
    /// Undoes <see cref="QuarantinePrivacyResetStores"/>. A file Images made again in the meantime
    /// is kept, and the quarantined one stays in the quarantine.
    /// </summary>
    public LocalDataRestoreResult RestoreQuarantined(LocalDataQuarantineResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var restored = 0;
        var failed = 0;
        foreach (var move in result.Moved.Reverse())
        {
            try
            {
                if (System.IO.Directory.Exists(move.DestinationPath))
                {
                    if (System.IO.Directory.Exists(move.SourcePath))
                        failed += MergeBack(move.DestinationPath, move.SourcePath);
                    else
                        System.IO.Directory.Move(move.DestinationPath, move.SourcePath);
                }
                else if (System.IO.File.Exists(move.DestinationPath) && !System.IO.File.Exists(move.SourcePath))
                {
                    System.IO.Directory.CreateDirectory(Path.GetDirectoryName(move.SourcePath)!);
                    System.IO.File.Move(move.DestinationPath, move.SourcePath);
                }
                else
                {
                    failed++;
                    continue;
                }

                restored++;
            }
            catch (Exception ex) when (IsStorageFailure(ex))
            {
                failed++;
            }
        }

        if (failed == 0 && result.BatchDirectory is { } batch)
        {
            TryDelete(Path.Combine(batch, "manifest.tsv"));
            TryDelete(Path.Combine(batch, PrivacyResetMarkerFileName));
            try { System.IO.Directory.Delete(batch, recursive: false); }
            catch (Exception ex) when (IsStorageFailure(ex)) { }
        }

        return new LocalDataRestoreResult(restored, failed);
    }

    /// <summary>
    /// Deletes each privacy reset folder whose <see cref="PrivacyResetUndoWindow"/> has passed. Images
    /// calls this once at start. A folder from before the reset left a marker is known by its
    /// manifest and aged by the folder's creation time. Returns how many went.
    /// </summary>
    public int PruneExpiredPrivacyResets()
    {
        var root = _getRoot();
        if (string.IsNullOrWhiteSpace(root))
            return 0;

        var now = _clock();
        var pruned = 0;
        try
        {
            var quarantine = Path.Combine(root, QuarantineDefinition.RelativePath);
            if (!System.IO.Directory.Exists(quarantine))
                return 0;

            foreach (var batch in System.IO.Directory.EnumerateDirectories(quarantine).ToArray())
            {
                if (!IsExpiredPrivacyReset(root, batch, now))
                    continue;

                try
                {
                    foreach (var file in System.IO.Directory.EnumerateFiles(batch, "*", SearchOption.AllDirectories))
                        System.IO.File.SetAttributes(file, FileAttributes.Normal);
                    System.IO.Directory.Delete(batch, recursive: true);
                    pruned++;
                }
                catch (Exception ex) when (IsStorageFailure(ex))
                {
                    // A file still in use; the next start tries again.
                }
            }
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
        }

        return pruned;
    }

    private static LocalDataStoreDefinition QuarantineDefinition
        => Definitions.Single(definition => definition.Id == "quarantine");

    private static bool IsExpiredPrivacyReset(string root, string batch, DateTimeOffset now)
    {
        var marker = Path.Combine(batch, PrivacyResetMarkerFileName);
        if (System.IO.File.Exists(marker))
        {
            return DateTimeOffset.TryParse(System.IO.File.ReadAllText(marker).Trim(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var resetAt) &&
                now - resetAt >= PrivacyResetUndoWindow;
        }

        var created = new DateTimeOffset(System.IO.Directory.GetCreationTimeUtc(batch), TimeSpan.Zero);
        return now - created >= PrivacyResetUndoWindow && IsUnmarkedPrivacyReset(root, batch);
    }

    /// <summary>
    /// V140-298: a reset made before the marker existed is known by its manifest. Every line moved,
    /// or failed to move, one of Images' own stores, and each moved store sits at the same place
    /// under the folder as it did under the app-data folder. Duplicate cleanup moves pictures, flat
    /// into its folder, and health repair writes a different header, so neither ever matches.
    /// </summary>
    private static bool IsUnmarkedPrivacyReset(string root, string batch)
    {
        try
        {
            var manifest = Path.Combine(batch, "manifest.tsv");
            if (!System.IO.File.Exists(manifest))
                return false;

            var lines = System.IO.File.ReadAllLines(manifest);
            if (lines.Length == 0 || lines[0] != "Images quarantine")
                return false;

            var moved = 0;
            foreach (var line in lines.Skip(1))
            {
                if (line.Length == 0 || line.StartsWith("Created: ", StringComparison.Ordinal))
                    continue;

                var fields = line.Split('\t', 3);
                if (fields.Length != 3 || !IsStorePath(root, fields[1]))
                    return false;
                if (fields[0] == "FAILED")
                    continue;
                if (fields[0] != "MOVED")
                    return false;

                var expected = Path.GetFullPath(Path.Combine(batch, Path.GetRelativePath(root, fields[1])));
                if (!string.Equals(Path.GetFullPath(fields[2]), expected, StringComparison.OrdinalIgnoreCase))
                    return false;
                moved++;
            }

            return moved > 0;
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            return false;
        }
    }

    // One of the stores in Definitions (the quarantine aside), or a file Images keeps beside a file store.
    private static bool IsStorePath(string root, string path)
    {
        var full = Path.GetFullPath(path);
        foreach (var definition in Definitions)
        {
            if (definition.Id == QuarantineDefinition.Id)
                continue;

            var store = Path.GetFullPath(Path.Combine(root, definition.RelativePath));
            if (full.Equals(store, StringComparison.OrdinalIgnoreCase))
                return true;
            if (!definition.IsDirectory &&
                string.Equals(Path.GetDirectoryName(full), Path.GetDirectoryName(store), StringComparison.OrdinalIgnoreCase) &&
                IsStoreFileName(Path.GetFileName(store), Path.GetFileName(full)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Returns why the path stayed, or null.</summary>
    private static string? MoveIntoBatch(string root, string path, string batch, List<DuplicateCleanupMoveResult> moved)
    {
        var destination = Path.Combine(batch, Path.GetRelativePath(root, path));
        try
        {
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (System.IO.File.Exists(path))
                System.IO.File.Move(path, destination);
            else
                System.IO.Directory.Move(path, destination);
            moved.Add(new DuplicateCleanupMoveResult(path, destination, []));
            return null;
        }
        catch (Exception ex) when (IsStorageFailure(ex) && System.IO.Directory.Exists(path))
        {
            // A folder with a file in use can't move as a whole. Move each file that isn't in use.
            foreach (var file in System.IO.Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).ToArray())
                MoveIntoBatch(root, file, batch, moved);
            return System.IO.Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories).Any() ? ex.Message : null;
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            return ex.Message;
        }
    }

    /// <summary>Moves files back into a folder Images made again, keeping the new ones. Returns how many stayed.</summary>
    private static int MergeBack(string from, string to)
    {
        var stayed = 0;
        foreach (var file in System.IO.Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories).ToArray())
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            try
            {
                if (System.IO.File.Exists(target))
                {
                    stayed++;
                    continue;
                }

                System.IO.Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                System.IO.File.Move(file, target);
            }
            catch (Exception ex) when (IsStorageFailure(ex))
            {
                stayed++;
            }
        }

        if (stayed == 0)
        {
            try { System.IO.Directory.Delete(from, recursive: true); }
            catch (Exception ex) when (IsStorageFailure(ex)) { }
        }

        return stayed;
    }

    public static string FormatBytes(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
        < 1024 * 1024 * 1024 => $"{bytes / (1024.0 * 1024.0):F1} MB",
        _ => $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB"
    };

    private static LocalDataStoreSnapshot Snapshot(string? root, LocalDataStoreDefinition definition)
    {
        if (string.IsNullOrWhiteSpace(root))
            return new LocalDataStoreSnapshot(definition, null, false, 0);

        var fullPath = Path.Combine(root, definition.RelativePath);
        try
        {
            var files = definition.IsDirectory ? [] : StoreFiles(fullPath);
            var exists = definition.IsDirectory
                ? System.IO.Directory.Exists(fullPath)
                : files.Length > 0;
            if (!exists)
                return new LocalDataStoreSnapshot(definition, fullPath, false, 0);

            var size = definition.IsDirectory
                ? System.IO.Directory.EnumerateFiles(fullPath, "*", SearchOption.AllDirectories)
                    .Sum(path => TryGetFileSize(path))
                : files.Sum(TryGetFileSize);
            return new LocalDataStoreSnapshot(definition, fullPath, true, size);
        }
        catch (Exception ex) when (IsStorageFailure(ex))
        {
            return new LocalDataStoreSnapshot(definition, fullPath, true, 0);
        }
    }

    /// <summary>
    /// The store's file and every copy Images keeps beside it: SQLite's -wal and -shm files, the
    /// copy a schema upgrade makes first (catalog.db.bak.v4-5), and a damaged file set aside under
    /// a dated name (catalog.db.set-aside-..., settings.db.corrupt-...). The list's size and the
    /// privacy reset both count them, so neither leaves file paths or photo places behind.
    /// </summary>
    internal static string[] StoreFiles(string fullPath)
    {
        var folder = Path.GetDirectoryName(fullPath);
        var name = Path.GetFileName(fullPath);
        if (string.IsNullOrEmpty(folder) || !System.IO.Directory.Exists(folder))
            return [];

        // The name test runs here rather than in the search pattern, because Windows matches a
        // pattern against short 8.3 names as well, and "catalog.db.*" also matches "catalog.db".
        return System.IO.Directory.EnumerateFiles(folder, name + "*")
            .Where(path => IsStoreFileName(name, Path.GetFileName(path)))
            .ToArray();
    }

    private static bool IsStoreFileName(string name, string file)
        => file.Equals(name, StringComparison.OrdinalIgnoreCase)
            || file.Equals(name + "-wal", StringComparison.OrdinalIgnoreCase)
            || file.Equals(name + "-shm", StringComparison.OrdinalIgnoreCase)
            || file.StartsWith(name + ".", StringComparison.OrdinalIgnoreCase);

    private static long TryGetFileSize(string path)
    {
        try { return System.IO.File.Exists(path) ? new FileInfo(path).Length : 0; }
        catch (Exception ex) when (IsStorageFailure(ex)) { return 0; }
    }

    private static void TryDelete(string path)
    {
        try { if (System.IO.File.Exists(path)) System.IO.File.Delete(path); }
        catch (Exception ex) when (IsStorageFailure(ex)) { }
    }

    private static bool IsStorageFailure(Exception ex)
        => ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException;

    private static LocalDataStoreDefinition File(
        string id,
        string displayName,
        string relativePath,
        LocalDataSensitivity sensitivity,
        bool rebuildable,
        LocalDataClearAction clearAction,
        string purpose)
        => new(id, displayName, relativePath, false, sensitivity, rebuildable, clearAction, purpose);

    private static LocalDataStoreDefinition Directory(
        string id,
        string displayName,
        string relativePath,
        LocalDataSensitivity sensitivity,
        bool rebuildable,
        LocalDataClearAction clearAction,
        string purpose)
        => new(id, displayName, relativePath, true, sensitivity, rebuildable, clearAction, purpose);
}
