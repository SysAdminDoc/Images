using System.Globalization;
using System.IO;
using System.Security;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Images.Localization;

namespace Images.Services;

public enum RecoveryOperationKind
{
    Move,
    Quarantine,
    Rename,
    Writeback,
    RecycleBin,

    /// <summary>
    /// A backup an interrupted rotate or crop left without saying which photo it holds. Restoring
    /// puts it back in its folder under a name the user picks; discarding sends it to the Recycle Bin.
    /// </summary>
    LeftoverBackup
}

public enum RecoveryRestoreStatus
{
    Restored,
    AlreadyRestored,
    MissingCurrentPath,
    NotRestorable,
    NotFound,
    Failed,

    /// <summary>Another file has taken the recorded path, so nothing was moved.</summary>
    FileChanged,

    /// <summary>A kept backup went to the Recycle Bin, or to quarantine, at the user's word.</summary>
    Discarded
}

public sealed record RecoverySidecarMove(string OriginalPath, string CurrentPath);

/// <summary>What a file looked like when it was recorded, to tell it from one that took its path later.</summary>
public sealed record RecoveryFileIdentity(long SizeBytes, DateTimeOffset ModifiedUtc)
{
    // FAT drives and some network shares keep times to the nearest two seconds.
    private static readonly TimeSpan ModifiedTolerance = TimeSpan.FromSeconds(2);

    public static RecoveryFileIdentity? TryRead(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists
                ? new RecoveryFileIdentity(info.Length, new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero))
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    public bool Matches(RecoveryFileIdentity other)
        => SizeBytes == other.SizeBytes && (ModifiedUtc - other.ModifiedUtc).Duration() <= ModifiedTolerance;
}

public sealed record RecoveryActionRecord(
    string Id,
    RecoveryOperationKind Kind,
    string Title,
    string Description,
    string OriginalPath,
    string CurrentPath,
    IReadOnlyList<RecoverySidecarMove> Sidecars,
    DateTimeOffset CreatedUtc,
    DateTimeOffset? ExpiresUtc,
    bool IsRestorable,
    string RestoreHint,
    string Status,
    DateTimeOffset? RestoredUtc = null,
    string? RestoredPath = null,
    RecoveryFileIdentity? CurrentFile = null,
    RecoveryFileIdentity? OriginalFile = null,
    string? BatchId = null,
    RecoveryFileIdentity? SidecarFile = null)
{
    public override string ToString() => $"{Title}, {Status}";

    [JsonIgnore]
    public string KindText => Kind switch
    {
        RecoveryOperationKind.Move => Strings.ReferenceBoardMove,
        RecoveryOperationKind.Quarantine => Strings.FileHealthScanQuarantine,
        RecoveryOperationKind.Rename => Strings.RenamePatternRename,
        RecoveryOperationKind.Writeback => Strings.RecoveryWriteback,
        RecoveryOperationKind.RecycleBin => Strings.RecoveryRecycleBin,
        RecoveryOperationKind.LeftoverBackup => Strings.RecoveryLeftoverBackup,
        _ => Strings.EditOperationHeaderOperation
    };

    [JsonIgnore]
    public string CreatedText => CreatedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);

    [JsonIgnore]
    public string PathText => !string.IsNullOrWhiteSpace(CurrentPath)
        ? CurrentPath
        : OriginalPath;

    [JsonIgnore]
    public string RestoreStateText
    {
        get
        {
            if (Status.Equals(StatusRestored, StringComparison.OrdinalIgnoreCase))
                return string.IsNullOrWhiteSpace(RestoredPath)
                    ? Strings.RecoveryRestored
                    : Strings.Format(nameof(Strings.RecoveryRestoredToFormat), RestoredPath);
            if (Status.Equals(StatusDiscarded, StringComparison.OrdinalIgnoreCase))
                return Strings.RecoveryCenterLeftoverDiscardedState;

            return IsRestorable ? Strings.RecoveryRestoreAvailable : RestoreHint;
        }
    }

    [JsonIgnore]
    public bool CanRestoreNow =>
        IsRestorable &&
        !Status.Equals(StatusRestored, StringComparison.OrdinalIgnoreCase) &&
        !Status.Equals(StatusDiscarded, StringComparison.OrdinalIgnoreCase);

    [JsonIgnore]
    public string ExpirationText => ExpiresUtc is null
        ? Strings.Format(nameof(Strings.RecoveryCenterRecordRetentionFormat), RecoveryCenterService.MaxRecordAge.Days)
        : Strings.Format(nameof(Strings.RecoveryCenterExpiresFormat), ExpiresUtc.Value.ToLocalTime().ToString("g", CultureInfo.CurrentCulture));

    public const string StatusOpen = "Open";
    public const string StatusPartial = "Partial";
    public const string StatusRestored = "Restored";
    public const string StatusMissing = "Missing";
    public const string StatusDiscarded = "Discarded";
}

public sealed record RecoveryRestoreResult(
    RecoveryRestoreStatus Status,
    RecoveryActionRecord? Record,
    string Message,
    string? RestoredPath);

/// <summary>What <see cref="RecoveryCenterService.RestoreBatch"/> did. Only files that had been moved count as restored.</summary>
public sealed record RecoveryBatchRestoreResult(int RestoredCount, int FailedCount, string Message);

/// <summary>
/// What <see cref="RecoveryCenterService.ClearLog"/> did: the old log waits at <paramref name="AsidePath"/>
/// until the Undo offer ends.
/// </summary>
public sealed record RecoveryLogClearing(string AsidePath, int KeptCount, int DroppedCount);

public sealed class RecoveryCenterService
{
    private const string LogFileName = "recovery-log.jsonl";

    // Appending looks only at the log's size, and reads the log once it has grown past this. That is
    // around 200 records.
    internal const long CompactAfterBytes = 128 * 1024;

    // Compaction drops records older than one year, and records that were restored or discarded. The
    // files they name are left alone.
    internal static readonly TimeSpan MaxRecordAge = TimeSpan.FromDays(365);

    private static readonly object PersistenceGate = new();

    // How long a write waits for another Images process to finish with the same log.
    private static readonly TimeSpan LogLockTimeout = TimeSpan.FromSeconds(10);

    // The size each log has to reach before it's worth reading again. Without it, a log that is still
    // large after compaction would be read on every append.
    private static readonly Dictionary<string, long> NextCompactionBytes = new(StringComparer.OrdinalIgnoreCase);

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.General)
    {
        WriteIndented = false,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly Func<string?> _getStorageRoot;
    private readonly Func<DateTimeOffset> _clock;
    private readonly Func<string, string[]> _readLines;

    public RecoveryCenterService(
        Func<string?>? getStorageRoot = null,
        Func<DateTimeOffset>? clock = null)
        : this(getStorageRoot, clock, File.ReadAllLines)
    {
    }

    internal RecoveryCenterService(
        Func<string?>? getStorageRoot,
        Func<DateTimeOffset>? clock,
        Func<string, string[]> readLines)
    {
        _getStorageRoot = getStorageRoot ?? (() => AppStorage.TryGetAppDirectory("recovery"));
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _readLines = readLines;
    }

    public string CleanupRulesText =>
        Strings.RecoveryRecoveryRecordsAreStoredIn;

    /// <summary>Records with the same <paramref name="batchId"/> can be undone together.</summary>
    public RecoveryActionRecord RecordMove(
        string sourcePath,
        string destinationPath,
        string title,
        string description,
        IEnumerable<RecoverySidecarMove>? sidecars = null,
        string? batchId = null)
        => AppendNew(
            RecoveryOperationKind.Move,
            sourcePath,
            destinationPath,
            title,
            description,
            isRestorable: true,
            restoreHint: Strings.RecoveryMovesCanBeRestoredWhile,
            sidecars,
            batchId: batchId);

    public RecoveryActionRecord RecordRename(
        string sourcePath,
        string destinationPath,
        string title,
        string description,
        IEnumerable<RecoverySidecarMove>? sidecars = null)
        => AppendNew(
            RecoveryOperationKind.Rename,
            sourcePath,
            destinationPath,
            title,
            description,
            isRestorable: true,
            restoreHint: Strings.RecoveryRenamesCanBeRestoredWhile,
            sidecars);

    internal RecoveryActionRecord RecordRenameDurable(
        string sourcePath,
        string destinationPath,
        string title,
        string description,
        IEnumerable<RecoverySidecarMove>? sidecars = null,
        string? batchId = null)
        => AppendNew(
            RecoveryOperationKind.Rename,
            sourcePath,
            destinationPath,
            title,
            description,
            isRestorable: true,
            restoreHint: Strings.RecoveryRenamesCanBeRestoredWhile,
            sidecars,
            requirePersistence: true,
            batchId: batchId);

    public RecoveryActionRecord RecordPartialRename(
        string sourcePath,
        string currentPath,
        string description,
        IEnumerable<RecoverySidecarMove>? sidecars = null)
        => AppendNew(
            RecoveryOperationKind.Rename,
            sourcePath,
            currentPath,
            Strings.RecoveryRenameNeedsAttention,
            description,
            isRestorable: false,
            restoreHint: Strings.RecoveryTheRenameCouldNotBe,
            sidecars,
            status: RecoveryActionRecord.StatusPartial);

    /// <summary>Records with the same <paramref name="batchId"/> can be undone together.</summary>
    public RecoveryActionRecord RecordQuarantine(
        string sourcePath,
        string destinationPath,
        string title,
        string description,
        IEnumerable<RecoverySidecarMove>? sidecars = null,
        string? batchId = null)
        => AppendNew(
            RecoveryOperationKind.Quarantine,
            sourcePath,
            destinationPath,
            title,
            description,
            isRestorable: true,
            restoreHint: Strings.RecoveryQuarantinedFilesCanBeRestored,
            sidecars,
            batchId: batchId);

    /// <summary>Records a change to a file. With <paramref name="backupPath"/>, the original can be put back.</summary>
    public RecoveryActionRecord RecordWriteback(
        string path,
        string title,
        string description,
        string? backupPath = null,
        string? batchId = null)
        => AppendNew(
            RecoveryOperationKind.Writeback,
            path,
            backupPath ?? path,
            title,
            description,
            isRestorable: backupPath is not null,
            restoreHint: backupPath is not null
                ? Strings.RecoveryTheCopyKeptBeforeThis
                : Strings.RecoveryNoCopyWasKeptBefore,
            sidecars: null,
            batchId: batchId);

    /// <summary>Records a file Images created next to a photo. Undoing it removes the file, unless it changed since.</summary>
    public RecoveryActionRecord RecordCreatedFile(
        string path,
        string title,
        string description,
        string? batchId = null)
        => AppendNew(
            RecoveryOperationKind.Writeback,
            path,
            path,
            title,
            description,
            isRestorable: true,
            restoreHint: Strings.RecoveryCenterCreatedFileHint,
            sidecars: null,
            batchId: batchId);

    /// <summary>
    /// Records a file sent to the Recycle Bin. With <paramref name="recycledPath"/>, where the shell
    /// put it, the file can be moved back from here while it is still in the bin, along with
    /// <paramref name="sidecars"/> that went to the bin with it.
    /// </summary>
    public RecoveryActionRecord RecordRecycleBin(
        string path,
        string title,
        string description,
        string? recycledPath = null,
        string? batchId = null,
        IEnumerable<RecoverySidecarMove>? sidecars = null)
        => AppendNew(
            RecoveryOperationKind.RecycleBin,
            path,
            recycledPath ?? path,
            title,
            description,
            isRestorable: recycledPath is not null,
            restoreHint: recycledPath is not null
                ? Strings.RecoveryCanBePutBackWhile
                : Strings.RecoveryRestoreThisItemFromThe,
            sidecars,
            batchId: batchId);

    /// <summary>
    /// Offers a backup an interrupted rotate or crop left without saying which photo it holds.
    /// Restoring moves it to <paramref name="suggestedPath"/>, or to a name the user picks, and only
    /// the user's Discard takes it away. Null when it is on offer already.
    /// </summary>
    internal RecoveryActionRecord? RecordLeftoverBackup(string backupPath, string suggestedPath, string title, string description)
    {
        var log = TryGetLogPath();
        var current = NormalizePathForStorage(backupPath);
        if (log is not null && File.Exists(log) && LoadLatestRecords(log).Values.Any(record =>
                record.Kind == RecoveryOperationKind.LeftoverBackup &&
                record.CanRestoreNow &&
                record.CurrentPath.Equals(current, StringComparison.OrdinalIgnoreCase)))
            return null;

        return AppendNew(
            RecoveryOperationKind.LeftoverBackup,
            suggestedPath,
            backupPath,
            title,
            description,
            isRestorable: true,
            restoreHint: Strings.RecoveryCenterLeftoverBackupHint,
            sidecars: null);
    }

    /// <summary>Puts an offered backup back in the folder it was found in, under <paramref name="fileName"/>.</summary>
    public RecoveryRestoreResult RestoreLeftoverBackup(string id, string fileName)
    {
        var record = FindLatestRecord(id);
        if (record is not { Kind: RecoveryOperationKind.LeftoverBackup })
            return new RecoveryRestoreResult(RecoveryRestoreStatus.NotFound, record, Strings.RecoveryRecoveryRecordWasNotFound, null);
        if (!record.CanRestoreNow)
            return Restore(record);

        // Windows drops trailing dots and spaces from a name, so they don't count.
        var name = (fileName ?? "").Trim().TrimEnd('.', ' ');
        if (name.Length == 0 ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            name.StartsWith(JpegTranTransformService.LeftoverPrefix, StringComparison.OrdinalIgnoreCase))
            return new RecoveryRestoreResult(RecoveryRestoreStatus.Failed, record, Strings.RecoveryCenterLeftoverNameInvalid, null);

        if (!Path.HasExtension(name))
            name += Path.GetExtension(record.CurrentPath);
        var folder = Path.GetDirectoryName(record.CurrentPath);
        return string.IsNullOrWhiteSpace(folder)
            ? new RecoveryRestoreResult(RecoveryRestoreStatus.Failed, record, Strings.RecoveryCenterTargetFolderMissing, null)
            : Restore(record with { OriginalPath = Path.Combine(folder, name) });
    }

    /// <summary>
    /// Discards an offered backup at the user's word. <paramref name="delete"/> sends it to the Recycle
    /// Bin, or to quarantine where there is none, and either gets a record here, so it can still come back.
    /// </summary>
    public RecoveryRestoreResult DiscardLeftoverBackup(string id, Func<string, RecycleBinDeleteResult> delete)
    {
        ArgumentNullException.ThrowIfNull(delete);
        var record = FindLatestRecord(id);
        if (record is not { Kind: RecoveryOperationKind.LeftoverBackup })
            return new RecoveryRestoreResult(RecoveryRestoreStatus.NotFound, record, Strings.RecoveryRecoveryRecordWasNotFound, null);
        // Says it was put back or discarded already.
        if (!record.CanRestoreNow)
            return Restore(record);
        if (!File.Exists(record.CurrentPath))
        {
            var missing = record with { Status = RecoveryActionRecord.StatusMissing };
            AppendRecord(missing);
            return new RecoveryRestoreResult(RecoveryRestoreStatus.MissingCurrentPath, missing, Strings.RecoveryTheRecoverySourceFileNo, null);
        }

        if (!IsRecordedFileInPlace(record))
            return new RecoveryRestoreResult(RecoveryRestoreStatus.FileChanged, record, Strings.Format(nameof(Strings.RecoveryCenterFileChangedFormat), record.CurrentPath), null);

        var name = Path.GetFileName(record.CurrentPath);
        var deleted = delete(record.CurrentPath);
        if (deleted.Status == RecycleBinDeleteStatus.Deleted)
        {
            RecordRecycleBin(
                record.CurrentPath,
                Strings.MainSentToRecycleBin,
                Strings.Format(nameof(Strings.RecoveryCenterLeftoverDiscardedFormat), name),
                deleted.RecycledPath);
        }
        else if (deleted.Status != RecycleBinDeleteStatus.Quarantined)
        {
            return new RecoveryRestoreResult(
                RecoveryRestoreStatus.Failed,
                record,
                deleted.ErrorMessage is { } error ? Strings.Format(nameof(Strings.RecoveryRestoreFailedFormat), error) : Strings.RecoveryCenterLeftoverNotDiscarded,
                null);
        }

        var discarded = record with { Status = RecoveryActionRecord.StatusDiscarded, RestoredUtc = _clock() };
        AppendRecord(discarded);
        return new RecoveryRestoreResult(
            RecoveryRestoreStatus.Discarded,
            discarded,
            Strings.Format(nameof(Strings.RecoveryCenterLeftoverDiscardedFormat), name),
            null);
    }

    public IReadOnlyList<RecoveryActionRecord> ListRecent(int maxCount = 200)
    {
        if (maxCount <= 0)
            return [];

        var path = TryGetLogPath();
        if (path is null || !File.Exists(path))
            return [];

        return LoadLatestRecords(path).Values
            .OrderByDescending(record => record.CreatedUtc)
            .ThenByDescending(record => record.Id, StringComparer.OrdinalIgnoreCase)
            .Take(maxCount)
            .ToArray();
    }

    public string? ResolveRevealPath(string id)
    {
        var record = FindLatestRecord(id);
        if (record is null)
            return null;

        foreach (var candidate in new[] { record.CurrentPath, record.RestoredPath, record.OriginalPath })
        {
            if (string.IsNullOrWhiteSpace(candidate))
                continue;

            if (File.Exists(candidate) || Directory.Exists(candidate))
                return candidate;

            var folder = Path.GetDirectoryName(candidate);
            if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
                return folder;
        }

        return null;
    }

    public RecoveryRestoreResult Restore(string id)
    {
        var record = FindLatestRecord(id);
        return record is null
            ? new RecoveryRestoreResult(RecoveryRestoreStatus.NotFound, null, Strings.RecoveryRecoveryRecordWasNotFound, null)
            : Restore(record);
    }

    /// <summary>The records of one cleanup that can still be restored, newest first.</summary>
    public IReadOnlyList<RecoveryActionRecord> ListRestorableBatch(string batchId)
    {
        var path = TryGetLogPath();
        if (path is null || !File.Exists(path))
            return [];

        return LoadLatestRecords(path).Values
            .Where(record => record.BatchId == batchId && record.CanRestoreNow)
            .Reverse()
            .OrderByDescending(record => record.CreatedUtc)
            .ToArray();
    }

    /// <summary>Undoes a whole cleanup, newest change first.</summary>
    public RecoveryBatchRestoreResult RestoreBatch(string batchId)
    {
        var restored = 0;
        var failed = 0;
        var missing = new List<string>();
        foreach (var record in ListRestorableBatch(batchId))
        {
            var status = Restore(record).Status;
            if (status != RecoveryRestoreStatus.Restored)
            {
                failed++;
                // Emptied from the Recycle Bin or deleted from quarantine since; say which.
                if (status == RecoveryRestoreStatus.MissingCurrentPath)
                    missing.Add(Path.GetFileName(record.OriginalPath));
            }
            else if (record.Kind != RecoveryOperationKind.Writeback)
            {
                restored++;
            }
        }

        var message = failed == 0
            ? Strings.FormatPlural("RecoveryCenterBatchRestoredFormat", restored)
            : Strings.FormatPlural("RecoveryCenterBatchPartialFormat", restored, restored, failed);
        if (missing.Count > 0)
            message += " " + Strings.Format(nameof(Strings.RecoveryCenterBatchMissingFormat), NameList(missing));

        return new RecoveryBatchRestoreResult(restored, failed, message);
    }

    /// <summary>
    /// Clears the log of records that can no longer put anything back: restored ones, and ones whose
    /// file or backup is gone. The old log is moved aside, so <see cref="UndoClearLog"/> can bring
    /// every record back until <see cref="FinishClearLog"/> deletes it. No file a record names is
    /// touched. Null when there is no log.
    /// </summary>
    public RecoveryLogClearing? ClearLog()
    {
        var path = TryGetLogPath();
        if (path is null || !File.Exists(path))
            return null;

        return UnderLogLock(path, () =>
        {
            var records = LoadLatestRecords(path);
            var kept = records.Values
                .Where(record => record.CanRestoreNow && !string.IsNullOrWhiteSpace(record.CurrentPath) && File.Exists(record.CurrentPath))
                .OrderBy(record => record.CreatedUtc)
                .ThenBy(record => record.Id, StringComparer.OrdinalIgnoreCase)
                .Select(record => JsonSerializer.Serialize(record, JsonOptions))
                .ToList();
            var aside = path + ".cleared-" + Guid.NewGuid().ToString("N");
            File.Move(path, aside);
            try
            {
                if (kept.Count > 0)
                    File.WriteAllLines(path, kept);
            }
            catch
            {
                File.Move(aside, path, overwrite: true);
                throw;
            }

            NextCompactionBytes.Remove(path);
            return new RecoveryLogClearing(aside, kept.Count, records.Count - kept.Count);
        });
    }

    /// <summary>
    /// Puts back the log <see cref="ClearLog"/> set aside, followed by anything recorded since. Throws
    /// when it can't, and then changes nothing.
    /// </summary>
    public void UndoClearLog(RecoveryLogClearing clearing)
    {
        ArgumentNullException.ThrowIfNull(clearing);
        var path = TryGetLogPath() ?? throw new IOException(Strings.RecoveryCenterTargetFolderMissing);

        UnderLogLock(path, () =>
        {
            // The later line for a record wins, so records written since the clear stay current. A
            // log that can't be read fails the undo rather than losing its records.
            var since = File.Exists(path) ? _readLines(path) : [];
            var tempPath = path + ".undo-" + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllLines(tempPath, _readLines(clearing.AsidePath).Concat(since));
                File.Move(tempPath, path, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }

            File.Delete(clearing.AsidePath);
            NextCompactionBytes.Remove(path);
            return true;
        });
    }

    /// <summary>Deletes the log <see cref="ClearLog"/> set aside, once Undo is no longer offered.</summary>
    public void FinishClearLog(RecoveryLogClearing clearing)
    {
        ArgumentNullException.ThrowIfNull(clearing);
        try
        {
            File.Delete(clearing.AsidePath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            // It is only an old copy of the log; the next clear leaves its own.
        }
    }

    private const int MaxNamedFiles = 5;

    private static string NameList(IReadOnlyList<string> names)
    {
        var shown = string.Join(", ", names.Take(MaxNamedFiles));
        return names.Count <= MaxNamedFiles
            ? shown
            : Strings.Format(nameof(Strings.RecoveryCenterBatchMissingMoreFormat), shown, names.Count - MaxNamedFiles);
    }

    private RecoveryRestoreResult Restore(RecoveryActionRecord record)
    {
        if (!record.IsRestorable)
            return new RecoveryRestoreResult(RecoveryRestoreStatus.NotRestorable, record, record.RestoreHint, null);

        if (record.Status.Equals(RecoveryActionRecord.StatusRestored, StringComparison.OrdinalIgnoreCase))
        {
            return new RecoveryRestoreResult(
                RecoveryRestoreStatus.AlreadyRestored,
                record,
                Strings.RecoveryThisRecordWasAlreadyRestored,
                record.RestoredPath);
        }

        if (record.Status.Equals(RecoveryActionRecord.StatusDiscarded, StringComparison.OrdinalIgnoreCase))
            return new RecoveryRestoreResult(RecoveryRestoreStatus.NotRestorable, record, Strings.RecoveryCenterLeftoverDiscardedState, null);

        if (string.IsNullOrWhiteSpace(record.CurrentPath) || !File.Exists(record.CurrentPath))
        {
            var missing = record with { Status = RecoveryActionRecord.StatusMissing };
            AppendRecord(missing);
            return new RecoveryRestoreResult(
                RecoveryRestoreStatus.MissingCurrentPath,
                missing,
                Strings.RecoveryTheRecoverySourceFileNo,
                null);
        }

        if (!IsRecordedFileInPlace(record))
        {
            return new RecoveryRestoreResult(
                RecoveryRestoreStatus.FileChanged,
                record,
                Strings.Format(nameof(Strings.RecoveryCenterFileChangedFormat), record.CurrentPath),
                null);
        }

        if (record.Kind == RecoveryOperationKind.Writeback)
        {
            return record.CurrentPath.Equals(record.OriginalPath, StringComparison.OrdinalIgnoreCase)
                ? RemoveCreatedFile(record)
                : RestoreWriteback(record);
        }

        try
        {
            var targetPath = ResolveRestorePath(record.OriginalPath);
            var targetFolder = Path.GetDirectoryName(targetPath);
            if (string.IsNullOrWhiteSpace(targetFolder))
                throw new IOException(Strings.RecoveryCenterOriginalFolderMissing);

            Directory.CreateDirectory(targetFolder);
            File.Move(record.CurrentPath, targetPath);
            if (record.Kind == RecoveryOperationKind.RecycleBin)
                ShellRecycleBin.ForgetRestoredItem(record.CurrentPath);

            var restoredSidecars = RestoreSidecars(record, targetPath);
            var restored = record with
            {
                Status = RecoveryActionRecord.StatusRestored,
                RestoredUtc = _clock(),
                RestoredPath = targetPath
            };
            AppendRecord(restored);

            var sidecarText = restoredSidecars == 0
                ? string.Empty
                : " " + (restoredSidecars == 1
                    ? Strings.RecoverySidecarRestoredOne
                    : Strings.Format(nameof(Strings.RecoverySidecarRestoredManyFormat), restoredSidecars));
            return new RecoveryRestoreResult(
                RecoveryRestoreStatus.Restored,
                restored,
                Strings.Format(nameof(Strings.RecoveryRestoredToSentenceFormat), targetPath) + sidecarText,
                targetPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        {
            return new RecoveryRestoreResult(
                RecoveryRestoreStatus.Failed,
                record,
                Strings.Format(nameof(Strings.RecoveryRestoreFailedFormat), ex.Message),
                null);
        }
    }

    /// <summary>
    /// False when the file at the record's current path isn't the one that was recorded. A file Images
    /// changed itself since then still counts, and so does one from a log that didn't store this yet.
    /// </summary>
    internal bool IsRecordedFileInPlace(RecoveryActionRecord record)
    {
        if (record.CurrentFile is null || RecoveryFileIdentity.TryRead(record.CurrentPath) is not { } current)
            return true;

        if (record.CurrentFile.Matches(current))
            return true;

        var path = TryGetLogPath();
        return path is not null && File.Exists(path) &&
            LoadLatestRecords(path).Values.Any(later =>
                later.Kind == RecoveryOperationKind.Writeback &&
                later.CreatedUtc >= record.CreatedUtc &&
                later.OriginalFile?.Matches(current) == true);
    }

    private RecoveryRestoreResult RemoveCreatedFile(RecoveryActionRecord record)
    {
        try
        {
            File.Delete(record.CurrentPath);
            var removed = record with { Status = RecoveryActionRecord.StatusRestored, RestoredUtc = _clock() };
            AppendRecord(removed);
            return new RecoveryRestoreResult(
                RecoveryRestoreStatus.Restored,
                removed,
                Strings.Format(nameof(Strings.RecoveryCenterCreatedFileRemovedFormat), Path.GetFileName(record.CurrentPath)),
                null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        {
            return new RecoveryRestoreResult(RecoveryRestoreStatus.Failed, record, Strings.Format(nameof(Strings.RecoveryRestoreFailedFormat), ex.Message), null);
        }
    }

    /// <summary>
    /// Puts the kept copy back over the changed file. The changed file is copied first, and that
    /// copy gets a record of its own, so this can be undone too. The kept copy stays where it is.
    /// </summary>
    private RecoveryRestoreResult RestoreWriteback(RecoveryActionRecord record)
    {
        var targetPath = NormalizePathForStorage(record.OriginalPath);
        var temporaryPath = "";
        try
        {
            var folder = Path.GetDirectoryName(targetPath);
            if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(targetPath))
                throw new IOException(Strings.RecoveryCenterFileFolderMissing);

            var changedCopy = File.Exists(targetPath)
                ? WritebackGuardService.CreateBackup(targetPath, WritebackBackupMode.AppLocal)
                  ?? throw new IOException(Strings.RecoveryCenterCopyFirstFailed)
                : null;

            Directory.CreateDirectory(folder);
            temporaryPath = Path.Combine(folder, $".images-{Guid.NewGuid():N}{Path.GetExtension(targetPath)}.tmp");
            File.Copy(record.CurrentPath, temporaryPath);
            // A thumbnailer or metadata reader may still have the changed file open for a moment.
            ImageExportService.MoveIntoPlaceWithRetry(temporaryPath, targetPath);
            // Back into the sidecar the photo owns, which may be its stem "photo.xmp" (V140-340),
            // unless it was changed after the edit (a rating or keyword added since, V140-347).
            string? sidecarKept = null;
            if (File.Exists(record.CurrentPath + ".xmp"))
            {
                var ownSidecar = SidecarCompanionFiles.SidecarPathFor(targetPath);
                if (record.SidecarFile is { } written && RecoveryFileIdentity.TryRead(ownSidecar) is { } now && !written.Matches(now))
                    sidecarKept = Strings.Format(nameof(Strings.RecoverySidecarChangedSinceFormat), Path.GetFileName(ownSidecar));
                // A record without the sidecar's identity (v0.2.33's) kept "photo.jpg.xmp", so a stem
                // sidecar found in its place can't be told from one changed since, and stays.
                else if (record.SidecarFile is null && !ownSidecar.Equals(targetPath + ".xmp", StringComparison.OrdinalIgnoreCase))
                    sidecarKept = Strings.Format(nameof(Strings.RecoverySidecarNotCheckedFormat), Path.GetFileName(ownSidecar));
                else
                    File.Copy(record.CurrentPath + ".xmp", ownSidecar, overwrite: true);
            }

            var restored = record with
            {
                Status = RecoveryActionRecord.StatusRestored,
                RestoredUtc = _clock(),
                RestoredPath = targetPath
            };
            AppendRecord(restored);
            if (changedCopy is not null)
                RecordWriteback(
                    targetPath,
                    Strings.MainToastOriginalPutBack,
                    Strings.Format(nameof(Strings.RecoveryPutBackTheCopyOfFormat), Path.GetFileName(targetPath), record.Title),
                    changedCopy);

            var message = Strings.Format(nameof(Strings.RecoveryPutBackTheCopyOfFormat2), Path.GetFileName(targetPath));
            return new RecoveryRestoreResult(
                RecoveryRestoreStatus.Restored,
                restored,
                sidecarKept is null ? message : $"{message} {sidecarKept}",
                targetPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        {
            return new RecoveryRestoreResult(RecoveryRestoreStatus.Failed, record, Strings.Format(nameof(Strings.RecoveryRestoreFailedFormat), ex.Message), null);
        }
        finally
        {
            if (temporaryPath.Length > 0 && File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    private RecoveryActionRecord AppendNew(
        RecoveryOperationKind kind,
        string sourcePath,
        string destinationPath,
        string title,
        string description,
        bool isRestorable,
        string restoreHint,
        IEnumerable<RecoverySidecarMove>? sidecars,
        string status = RecoveryActionRecord.StatusOpen,
        bool requirePersistence = false,
        string? batchId = null)
    {
        var created = _clock();
        var originalPath = NormalizePathForStorage(sourcePath);
        var currentPath = NormalizePathForStorage(destinationPath);
        var record = new RecoveryActionRecord(
            Guid.NewGuid().ToString("N"),
            kind,
            title,
            description,
            originalPath,
            currentPath,
            sidecars?.Select(NormalizeSidecar).ToArray() ?? [],
            created,
            ExpiresUtc: null,
            isRestorable,
            restoreHint,
            status,
            CurrentFile: RecoveryFileIdentity.TryRead(currentPath),
            OriginalFile: kind == RecoveryOperationKind.Writeback ? RecoveryFileIdentity.TryRead(originalPath) : null,
            BatchId: batchId,
            // The photo's sidecar as the change left it, when a copy of it was kept (V140-347).
            SidecarFile: kind == RecoveryOperationKind.Writeback && File.Exists(currentPath + ".xmp")
                ? RecoveryFileIdentity.TryRead(SidecarCompanionFiles.SidecarPathFor(originalPath))
                : null);
        if (!AppendRecord(record) && requirePersistence)
            throw new IOException(Strings.RecoveryCenterRecordNotWritten);
        return record;
    }

    private bool AppendRecord(RecoveryActionRecord record)
    {
        var path = TryGetLogPath();
        if (path is null)
            return false;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var line = JsonSerializer.Serialize(record, JsonOptions) + Environment.NewLine;
            return UnderLogLock(path, () =>
            {
                File.AppendAllText(path, line);
                CompactLogIfNeeded(path);
                return true;
            });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        {
            // Recovery logging should never block the destructive operation that already succeeded.
            return false;
        }
    }

    private RecoveryActionRecord? FindLatestRecord(string id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;

        var path = TryGetLogPath();
        if (path is null || !File.Exists(path))
            return null;

        return LoadLatestRecords(path).GetValueOrDefault(id);
    }

    private Dictionary<string, RecoveryActionRecord> LoadLatestRecords(string path)
    {
        string[] lines;
        try
        {
            lines = UnderLogLock(path, () => ReadLines(path));
        }
        catch (IOException)
        {
            // Another Images process kept the log past the wait.
            lines = [];
        }

        var records = new Dictionary<string, RecoveryActionRecord>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;

            try
            {
                var record = JsonSerializer.Deserialize<RecoveryActionRecord>(line, JsonOptions);
                if (record is not null && !string.IsNullOrWhiteSpace(record.Id))
                    records[record.Id] = record;
            }
            catch (JsonException)
            {
                // Keep the recovery center usable if one record is corrupt.
            }
        }

        return records;
    }

    /// <summary>
    /// Runs <paramref name="action"/> while no other thread here and no other Images process touches
    /// the log. Appends from two processes at once could fail or tear a line, and a rewrite could drop
    /// a line the other process had just added. Throws an IOException when the log stays busy.
    /// </summary>
    private static T UnderLogLock<T>(string path, Func<T> action)
    {
        lock (PersistenceGate)
        {
            using var mutex = new Mutex(initiallyOwned: false, LogMutexName(path));
            bool owned;
            try
            {
                owned = mutex.WaitOne(LogLockTimeout);
            }
            catch (AbandonedMutexException)
            {
                // A process ended while it held the log. A line it left torn is skipped when read.
                owned = true;
            }

            if (!owned)
                throw new IOException(Strings.RecoveryCenterLogBusy);

            try
            {
                return action();
            }
            finally
            {
                mutex.ReleaseMutex();
            }
        }
    }

    /// <summary>One name per log, the same in every Images process of this Windows session.</summary>
    internal static string LogMutexName(string path)
    {
        var key = Encoding.UTF8.GetBytes(NormalizePathForStorage(path).ToUpperInvariant());
        return @"Local\Images-recovery-log-" + Convert.ToHexStringLower(SHA256.HashData(key))[..32];
    }

    private void CompactLogIfNeeded(string path)
    {
        var length = new FileInfo(path).Length;
        if (length < NextCompactionBytes.GetValueOrDefault(path, CompactAfterBytes))
            return;

        var records = LoadLatestRecords(path);
        if (records.Count == 0)
            return;

        var oldest = _clock() - MaxRecordAge;
        var tempPath = path + ".compact-" + Guid.NewGuid().ToString("N");
        try
        {
            var compacted = records.Values
                .Where(record =>
                    record.CreatedUtc >= oldest &&
                    !record.Status.Equals(RecoveryActionRecord.StatusRestored, StringComparison.OrdinalIgnoreCase) &&
                    !record.Status.Equals(RecoveryActionRecord.StatusDiscarded, StringComparison.OrdinalIgnoreCase))
                .OrderBy(record => record.CreatedUtc)
                .ThenBy(record => record.Id, StringComparer.OrdinalIgnoreCase)
                .Select(record => JsonSerializer.Serialize(record, JsonOptions));
            File.WriteAllLines(tempPath, compacted);
            File.Move(tempPath, path, overwrite: true);
            length = new FileInfo(path).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        {
            try
            {
                if (File.Exists(tempPath))
                    File.Delete(tempPath);
            }
            catch (Exception cleanupEx) when (cleanupEx is IOException or UnauthorizedAccessException or SecurityException)
            {
            }
        }

        NextCompactionBytes[path] = length + CompactAfterBytes;
    }

    private int RestoreSidecars(RecoveryActionRecord record, string restoredImagePath)
    {
        var restored = 0;
        foreach (var sidecar in record.Sidecars)
        {
            if (string.IsNullOrWhiteSpace(sidecar.CurrentPath) || !File.Exists(sidecar.CurrentPath))
                continue;

            try
            {
                var sidecarTarget = ResolveRestorePath(TargetSidecarPath(sidecar.OriginalPath, record.OriginalPath, restoredImagePath));
                var folder = Path.GetDirectoryName(sidecarTarget);
                if (string.IsNullOrWhiteSpace(folder))
                    continue;

                Directory.CreateDirectory(folder);
                File.Move(sidecar.CurrentPath, sidecarTarget);
                if (record.Kind == RecoveryOperationKind.RecycleBin)
                    ShellRecycleBin.ForgetRestoredItem(sidecar.CurrentPath);
                restored++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
            {
                // Best-effort sidecar recovery; the primary file restore has already succeeded.
            }
        }

        return restored;
    }

    private static string TargetSidecarPath(string originalSidecarPath, string originalImagePath, string restoredImagePath)
    {
        if (originalSidecarPath.Equals(originalImagePath + ".xmp", StringComparison.OrdinalIgnoreCase))
            return restoredImagePath + ".xmp";

        var originalFolder = Path.GetDirectoryName(originalImagePath);
        var originalStem = Path.GetFileNameWithoutExtension(originalImagePath);
        var sidecarFolder = Path.GetDirectoryName(originalSidecarPath);
        var sidecarName = Path.GetFileName(originalSidecarPath);
        if (!string.IsNullOrWhiteSpace(originalFolder) &&
            !string.IsNullOrWhiteSpace(sidecarFolder) &&
            !string.IsNullOrWhiteSpace(originalStem) &&
            sidecarFolder.Equals(originalFolder, StringComparison.OrdinalIgnoreCase) &&
            sidecarName.Equals(originalStem + ".xmp", StringComparison.OrdinalIgnoreCase))
        {
            var restoredFolder = Path.GetDirectoryName(restoredImagePath) ?? sidecarFolder;
            var restoredStem = Path.GetFileNameWithoutExtension(restoredImagePath);
            return Path.Combine(restoredFolder, restoredStem + ".xmp");
        }

        return originalSidecarPath;
    }

    private static RecoverySidecarMove NormalizeSidecar(RecoverySidecarMove sidecar)
        => new(NormalizePathForStorage(sidecar.OriginalPath), NormalizePathForStorage(sidecar.CurrentPath));

    private static string NormalizePathForStorage(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return string.Empty;

        try
        {
            return Path.GetFullPath(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        {
            return path;
        }
    }

    private static string ResolveRestorePath(string preferredPath)
    {
        var normalized = NormalizePathForStorage(preferredPath);
        if (string.IsNullOrWhiteSpace(normalized))
            throw new IOException(Strings.RecoveryCenterTargetMissing);

        if (DevicePath.IsDeviceNamespace(normalized))
            throw new IOException(Strings.RecoveryCenterTargetDevicePath);

        if (!Path.IsPathFullyQualified(normalized))
            throw new IOException(Strings.RecoveryCenterTargetNotQualified);

        if (!File.Exists(normalized) && !Directory.Exists(normalized))
            return normalized;

        var folder = Path.GetDirectoryName(normalized);
        if (string.IsNullOrWhiteSpace(folder))
            throw new IOException(Strings.RecoveryCenterTargetFolderMissing);

        var stem = Path.GetFileNameWithoutExtension(normalized);
        var extension = Path.GetExtension(normalized);
        for (var i = 1; i < 10_000; i++)
        {
            var suffix = i == 1 ? " (restored)" : $" (restored {i})";
            var candidate = Path.Combine(folder, stem + suffix + extension);
            if (!File.Exists(candidate) && !Directory.Exists(candidate))
                return candidate;
        }

        return Path.Combine(folder, $"{stem}-restored-{Guid.NewGuid():N}{extension}");
    }

    private string? TryGetLogPath()
    {
        var root = _getStorageRoot();
        return string.IsNullOrWhiteSpace(root) ? null : Path.Combine(root, LogFileName);
    }

    private string[] ReadLines(string path)
    {
        try
        {
            return _readLines(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return [];
        }
    }
}
