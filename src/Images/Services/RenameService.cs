using System.IO;
using System.Security;
using System.Text;
using Images.Localization;

namespace Images.Services;

/// <summary>
/// Commits a stem+extension rename to disk with conflict resolution and a bounded undo stack.
/// No threading — callers invoke from the UI thread after debounce.
/// </summary>
public sealed class RenameService
{
    /// <param name="Paired">The other file of a RAW+JPEG pair renamed in the same step, so one undo puts both back.</param>
    /// <param name="Batch">Every rename of a pattern run, this one first, so one undo puts the run back.</param>
    public sealed record UndoEntry(
        string FromPath,
        string ToPath,
        DateTime At,
        RecoveryActionRecord? RecoveryRecord = null,
        UndoEntry? Paired = null,
        IReadOnlyList<UndoEntry>? Batch = null);

    public enum MoveStatus
    {
        NoChange,
        Moved,
        SkippedMissing,
        Failed,
        RolledBack,
        RollbackFailed,
    }

    public sealed record MoveOutcome(
        string SourcePath,
        string DestinationPath,
        MoveStatus Status,
        string? Error = null);

    public sealed record CommitResult(
        string OriginalPath,
        string FinalPath,
        bool Changed,
        MoveOutcome Primary,
        IReadOnlyList<MoveOutcome> Sidecars,
        RecoveryActionRecord? RecoveryRecord)
    {
        /// <summary>The other file of a RAW+JPEG pair, renamed along with this one.</summary>
        public CommitResult? Paired { get; init; }
    }

    public sealed class RenameTransactionException : IOException
    {
        public RenameTransactionException(string message, CommitResult result, bool isPartialState, Exception innerException)
            : base(message, innerException)
        {
            Result = result;
            IsPartialState = isPartialState;
        }

        public CommitResult Result { get; }
        public bool IsPartialState { get; }
    }

    /// <summary>The undo would have moved a file other than the one that was renamed.</summary>
    public sealed class RenameUndoRefusedException(string message) : IOException(message);

    private static readonly char[] _invalid = Path.GetInvalidFileNameChars();
    private readonly LinkedList<UndoEntry> _undo = new();
    private readonly RecoveryCenterService _recoveryCenter;
    private readonly IRenameFileSystem _fileSystem;
    private const int MaxUndo = 10;

    public RenameService(RecoveryCenterService? recoveryCenter = null)
        : this(recoveryCenter ?? new RecoveryCenterService(), SystemRenameFileSystem.Instance)
    {
    }

    internal RenameService(RecoveryCenterService recoveryCenter, IRenameFileSystem fileSystem)
    {
        _recoveryCenter = recoveryCenter ?? throw new ArgumentNullException(nameof(recoveryCenter));
        _fileSystem = fileSystem ?? throw new ArgumentNullException(nameof(fileSystem));
    }

    public IReadOnlyCollection<UndoEntry> UndoHistory => _undo;

    public event EventHandler<UndoEntry>? Renamed;
    public event EventHandler<UndoEntry>? Undone;

    /// <summary>
    /// Strip invalid Windows filename characters, collapse whitespace, trim trailing dots/spaces.
    /// Returns an empty string if the result would be unusable.
    /// </summary>
    public static string Sanitize(string stem)
    {
        if (string.IsNullOrWhiteSpace(stem)) return string.Empty;
        var collapsed = new StringBuilder(stem.Length);
        var previousWasWhitespace = false;

        foreach (var c in stem.Trim())
        {
            if (char.IsWhiteSpace(c))
            {
                if (!previousWasWhitespace)
                    collapsed.Append(' ');
                previousWasWhitespace = true;
                continue;
            }

            if (Array.IndexOf(_invalid, c) >= 0)
                continue;

            collapsed.Append(c);
            previousWasWhitespace = false;
        }

        return collapsed.ToString().TrimEnd('.', ' ');
    }

    /// <summary>
    /// True when Windows keeps <paramref name="stem"/> for a device such as NUL or COM1. Everything
    /// after the first dot is ignored, so "nul.tar" counts, and so do trailing spaces and dots. A move
    /// to such a name on Windows 10 reaches the device and the file is gone.
    /// </summary>
    public static bool IsReservedDeviceName(string stem)
    {
        if (string.IsNullOrEmpty(stem)) return false;
        var dot = stem.IndexOf('.');
        var head = (dot >= 0 ? stem[..dot] : stem).TrimEnd(' ', '.');
        if (head.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            head.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            head.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            head.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            head.Equals("CONIN$", StringComparison.OrdinalIgnoreCase) ||
            head.Equals("CONOUT$", StringComparison.OrdinalIgnoreCase))
            return true;

        return head.Length == 4 &&
               (head.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                head.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
               head[3] is (>= '1' and <= '9') or '\u00B9' or '\u00B2' or '\u00B3';
    }

    /// <summary>
    /// Throws when <paramref name="stem"/> is a reserved device name, with a message that says why.
    /// </summary>
    public static void ThrowIfReservedDeviceName(string stem, string paramName)
    {
        if (IsReservedDeviceName(stem))
            throw new ArgumentException($"\"{stem}\" is a name Windows keeps for a device, so a file can't use it.", paramName);
    }

    /// <summary>
    /// Normalize a user-editable extension. Extensions are rename metadata, not paths:
    /// keep one leading dot, remove whitespace, remove invalid filename characters, and
    /// collapse accidental compound/path-like input into a single safe suffix.
    /// </summary>
    public static string NormalizeExtension(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension)) return string.Empty;

        var raw = extension.Trim().TrimStart('.');
        var filtered = new string(raw
            .Where(c => !char.IsWhiteSpace(c) && c != '.' && Array.IndexOf(_invalid, c) < 0)
            .ToArray());

        return filtered.Length == 0 ? string.Empty : "." + filtered;
    }

    public static bool IsSupportedTargetExtension(string extension)
        => IsSupportedTargetExtension(extension, currentPath: null);

    public static bool IsSupportedTargetExtension(string extension, string? currentPath)
    {
        var normalized = NormalizeExtension(extension);
        if (string.IsNullOrEmpty(normalized) ||
            !SupportedImageFormats.IsSupportedExtension(normalized))
            return false;

        var targetIsArchive = SupportedImageFormats.IsArchiveExtension(normalized);
        var currentIsArchive = currentPath is not null && SupportedImageFormats.IsArchive(currentPath);
        return currentIsArchive || targetIsArchive
            ? currentIsArchive && targetIsArchive
            : true;
    }

    /// <summary>
    /// Resolve the final on-disk path given a desired stem + extension.
    /// If the target exists (and isn't the same file), append " (2)", " (3)", etc.
    /// </summary>
    public static string ResolveTargetPath(string folder, string desiredStem, string extension, string? currentPath)
    {
        if (string.IsNullOrWhiteSpace(folder))
            throw new ArgumentException("Target folder is required.", nameof(folder));

        folder = Path.GetFullPath(folder);
        var ext = NormalizeExtension(extension);
        ValidateTargetExtension(ext, currentPath);

        var baseName = Sanitize(desiredStem);
        if (string.IsNullOrEmpty(baseName))
            throw new ArgumentException("Filename must contain at least one valid character.", nameof(desiredStem));
        ThrowIfReservedDeviceName(baseName, nameof(desiredStem));

        var candidate = Path.Combine(folder, baseName + ext);

        if (IsSame(candidate, currentPath)) return candidate;

        var counter = 2;
        while (TargetUnavailable(candidate, currentPath))
        {
            candidate = Path.Combine(folder, $"{baseName} ({counter}){ext}");
            counter++;
        }
        return candidate;
    }

    private static void ValidateTargetExtension(string extension, string? currentPath)
    {
        if (string.IsNullOrEmpty(extension))
            throw new ArgumentException("Extension must contain at least one supported format suffix.", nameof(extension));

        if (!IsSupportedTargetExtension(extension, currentPath))
            throw new ArgumentException($"Extension '{extension}' is not supported by Images.", nameof(extension));
    }

    private void ThrowIfMoveLeftNoFile(string targetPath)
    {
        if (!_fileSystem.FileExists(targetPath))
            throw new IOException($"Windows reported the rename as done, but {Path.GetFileName(targetPath)} doesn't exist, so nothing was recorded.");
    }

    private static bool IsSame(string a, string? b)
        => b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static bool IsExactSame(string a, string? b)
        => b is not null && string.Equals(NormalizePath(a), NormalizePath(b), StringComparison.Ordinal);

    private static bool TargetUnavailable(string candidate, string? currentPath)
        => (File.Exists(candidate) && !IsSame(candidate, currentPath)) ||
           (currentPath is not null && SidecarCompanionFiles.WouldOverwriteDestination(currentPath, candidate));

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }

    /// <summary>
    /// Move the file from <paramref name="currentPath"/> to the resolved target.
    /// Returns structured primary, sidecar, and durable recovery outcomes. The final path may differ
    /// from <paramref name="desiredStem"/>+ext if a collision forced a " (2)" suffix.
    /// Throws for invalid filename input so the UI can surface a clear validation error.
    /// </summary>
    public CommitResult Commit(string currentPath, string desiredStem, string extension)
    {
        if (!_fileSystem.FileExists(currentPath))
            return NoChange(currentPath);

        var clean = Sanitize(desiredStem);
        if (string.IsNullOrEmpty(clean))
            throw new ArgumentException("Filename must contain at least one valid character.", nameof(desiredStem));

        var folder = Path.GetDirectoryName(currentPath)!;
        string target = currentPath;
        for (var attempt = 0; attempt < 100; attempt++)
        {
            target = ResolveTargetPath(folder, clean, extension, currentPath);

            if (IsExactSame(target, currentPath)) return NoChange(currentPath);

            try
            {
                var result = MoveTransaction(currentPath, target, "Renamed image");
                var entry = new UndoEntry(currentPath, target, DateTime.Now, result.RecoveryRecord);
                _undo.AddFirst(entry);
                while (_undo.Count > MaxUndo) _undo.RemoveLast();
                Renamed?.Invoke(this, entry);
                return result;
            }
            catch (IOException ex) when (ex is not RenameTransactionException &&
                                         _fileSystem.FileExists(target) &&
                                         !IsSame(target, currentPath))
            {
                clean = $"{Sanitize(desiredStem)} ({attempt + 2})";
            }
        }

        throw new IOException("Rename could not resolve an available target after 100 attempts.");
    }

    /// <summary>
    /// Renames both files of a RAW+JPEG pair to <paramref name="desiredStem"/>, each keeping its own
    /// extension, with their sidecars. Both get the same stem, so a " (2)" suffix is picked that is
    /// free for both. When the second file can't be renamed the first is put back. One undo entry
    /// covers the pair.
    /// </summary>
    public CommitResult CommitPair(string currentPath, string pairedPath, string desiredStem)
    {
        if (!_fileSystem.FileExists(pairedPath))
            return Commit(currentPath, desiredStem, Path.GetExtension(currentPath));
        if (!_fileSystem.FileExists(currentPath))
            return NoChange(currentPath);

        var clean = Sanitize(desiredStem);
        if (string.IsNullOrEmpty(clean))
            throw new ArgumentException("Filename must contain at least one valid character.", nameof(desiredStem));
        ThrowIfReservedDeviceName(clean, nameof(desiredStem));

        var folder = Path.GetFullPath(Path.GetDirectoryName(currentPath)!);
        var extension = Path.GetExtension(currentPath);
        var pairedExtension = Path.GetExtension(pairedPath);
        for (var counter = 1; counter <= 100; counter++)
        {
            var stem = counter == 1 ? clean : $"{clean} ({counter})";
            var target = Path.Combine(folder, stem + extension);
            var pairedTarget = Path.Combine(folder, stem + pairedExtension);
            if (IsExactSame(target, currentPath) && IsExactSame(pairedTarget, pairedPath))
                return NoChange(currentPath);
            if (TargetUnavailable(target, currentPath) || TargetUnavailable(pairedTarget, pairedPath))
                continue;

            var batchId = Guid.NewGuid().ToString("N");
            var result = MoveTransaction(currentPath, target, "Renamed image", batchId);
            CommitResult paired;
            try
            {
                paired = MoveTransaction(pairedPath, pairedTarget, "Renamed image", batchId);
            }
            catch (Exception ex) when (IsMoveFailure(ex))
            {
                try
                {
                    MoveTransaction(target, currentPath, "Reverted rename", batchId);
                }
                catch (Exception rollbackEx) when (IsMoveFailure(rollbackEx))
                {
                    throw new RenameTransactionException(
                        "Rename left files in a partial state. Open Recovery Center before making further changes.",
                        result,
                        isPartialState: true,
                        rollbackEx);
                }

                throw;
            }

            var now = DateTime.Now;
            var entry = new UndoEntry(
                currentPath,
                target,
                now,
                result.RecoveryRecord,
                new UndoEntry(pairedPath, pairedTarget, now, paired.RecoveryRecord));
            _undo.AddFirst(entry);
            while (_undo.Count > MaxUndo) _undo.RemoveLast();
            Renamed?.Invoke(this, entry);
            return result with { Paired = paired };
        }

        throw new IOException("Rename could not resolve an available target after 100 attempts.");
    }

    /// <summary>
    /// Revert a specific undo entry. Tries to put the file back at FromPath; if that path is now occupied
    /// by something else, it picks a safe alternative and records the actual restored path in the returned entry.
    /// Throws <see cref="RenameUndoRefusedException"/> when another file has taken the renamed file's place.
    /// </summary>
    public UndoEntry? Revert(UndoEntry entry)
    {
        if (entry.Batch is { Count: > 0 } batch)
            return RevertBatch(entry, batch);

        if (!File.Exists(entry.ToPath)) return null;
        var paired = entry.Paired is { } other && File.Exists(other.ToPath) ? other : null;
        ThrowIfReplaced(entry);
        if (paired is not null)
            ThrowIfReplaced(paired);

        var reverted = RevertOne(entry);
        if (paired is not null)
            reverted = reverted with { Paired = RevertOne(paired) };

        _undo.Remove(entry);
        Undone?.Invoke(this, reverted);
        return reverted;
    }

    /// <summary>
    /// Renames a whole pattern run as one step. A move whose target another file of the run still
    /// holds waits until that file has moved, and a ring of names is opened by stepping one file
    /// aside under a temporary name. Sidecars follow each file. The returned entry carries every
    /// rename in <see cref="UndoEntry.Batch"/>, so one undo puts the run back, and Recovery Center
    /// lists the run as one batch. A failure puts back whatever had moved, then throws.
    /// </summary>
    public UndoEntry? CommitBatch(IReadOnlyList<(string From, string To)> moves, CancellationToken cancellationToken = default)
    {
        var done = ExecuteMoves(moves, "Renamed image", Guid.NewGuid().ToString("N"), cancellationToken);
        if (done.Count == 0)
            return null;

        var now = DateTime.Now;
        var entries = done.Select(move => new UndoEntry(move.From, move.To, now, move.Record)).ToList();
        var head = entries[0] with { Batch = entries };
        _undo.AddFirst(head);
        while (_undo.Count > MaxUndo) _undo.RemoveLast();
        Renamed?.Invoke(this, head);
        return head;
    }

    private UndoEntry? RevertBatch(UndoEntry head, IReadOnlyList<UndoEntry> batch)
    {
        var present = batch.Where(entry => File.Exists(entry.ToPath)).ToList();
        if (present.Count == 0)
            return null;
        foreach (var entry in present)
            ThrowIfReplaced(entry);

        // A file someone has since put at an old name keeps it; the photo comes back as " (2)".
        var held = new HashSet<string>(present.Select(entry => entry.ToPath), StringComparer.OrdinalIgnoreCase);
        var moves = present.Select(entry =>
        {
            var target = entry.FromPath;
            if (File.Exists(target) && !held.Contains(target))
                target = ResolveTargetPath(Path.GetDirectoryName(target)!, Path.GetFileNameWithoutExtension(target), Path.GetExtension(target), entry.ToPath);
            return (entry.ToPath, target);
        }).ToList();

        var done = ExecuteMoves(moves, "Reverted rename", Guid.NewGuid().ToString("N"), CancellationToken.None);
        _undo.Remove(head);
        var now = DateTime.Now;
        var reverted = done.Select(move => new UndoEntry(move.From, move.To, now, move.Record)).ToList();
        if (reverted.Count == 0)
            return null;

        var revertedHead = reverted[0] with { Batch = reverted };
        Undone?.Invoke(this, revertedHead);
        return revertedHead;
    }

    private List<(string From, string To, RecoveryActionRecord? Record)> ExecuteMoves(
        IReadOnlyList<(string From, string To)> moves,
        string recoveryTitle,
        string batchId,
        CancellationToken cancellationToken,
        bool rollingBack = false)
    {
        var pending = moves
            .Where(move => !IsExactSame(move.From, move.To))
            .Select(move => (Original: move.From, Current: move.From, move.To))
            .ToList();
        var done = new List<(string From, string To, RecoveryActionRecord? Record)>();
        try
        {
            while (pending.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var holders = new HashSet<string>(pending.Select(move => move.Current), StringComparer.OrdinalIgnoreCase);
                var movedAny = false;
                for (var i = 0; i < pending.Count; i++)
                {
                    var move = pending[i];
                    if (holders.Contains(move.To) && !IsSame(move.To, move.Current))
                        continue;

                    var result = MoveTransaction(move.Current, move.To, recoveryTitle, batchId);
                    done.Add((move.Original, move.To, result.RecoveryRecord));
                    holders.Remove(move.Current);
                    pending.RemoveAt(i--);
                    movedAny = true;
                }

                if (!movedAny)
                {
                    // Every move left waits on another one: a ring of names. Stepping one file aside opens it.
                    var first = pending[0];
                    var aside = Path.Combine(
                        Path.GetDirectoryName(first.Current)!,
                        $"{Path.GetFileNameWithoutExtension(first.Current)}.images-rename-{Guid.NewGuid():N}{Path.GetExtension(first.Current)}");
                    MoveTransaction(first.Current, aside, recoveryTitle, batchId);
                    pending[0] = first with { Current = aside };
                }
            }

            return done;
        }
        catch (Exception ex) when (!rollingBack && (IsMoveFailure(ex) || ex is OperationCanceledException))
        {
            // Put back what moved, and any file still stepped aside, the same careful way.
            var back = done.Select(move => (move.To, move.From))
                .Concat(pending.Where(move => !IsSame(move.Current, move.Original)).Select(move => (move.Current, move.Original)))
                .ToList();
            try
            {
                ExecuteMoves(back, "Reverted rename", batchId, CancellationToken.None, rollingBack: true);
            }
            catch (Exception rollbackEx) when (IsMoveFailure(rollbackEx))
            {
                var first = done.Count > 0 ? done[0] : (pending[0].Original, pending[0].To, null);
                throw new RenameTransactionException(
                    "Rename left files in a partial state. Open Recovery Center before making further changes.",
                    new CommitResult(first.From, first.To, true, new MoveOutcome(first.From, first.To, MoveStatus.RollbackFailed, rollbackEx.Message), [], first.Record),
                    isPartialState: true,
                    rollbackEx);
            }

            throw;
        }
    }

    private void ThrowIfReplaced(UndoEntry entry)
    {
        if (entry.RecoveryRecord is { } recorded && !_recoveryCenter.IsRecordedFileInPlace(recorded))
            throw new RenameUndoRefusedException(
                Strings.Format(nameof(Strings.MainRenameUndoFileChangedFormat), Path.GetFileName(entry.ToPath)));
    }

    private UndoEntry RevertOne(UndoEntry entry)
    {
        var folder = Path.GetDirectoryName(entry.FromPath)!;
        var originalStem = Path.GetFileNameWithoutExtension(entry.FromPath);
        var originalExt = Path.GetExtension(entry.FromPath);

        string restoreTo = entry.ToPath;
        CommitResult? moved = null;
        for (var attempt = 0; attempt < 100; attempt++)
        {
            restoreTo = ResolveTargetPath(folder, originalStem, originalExt, entry.ToPath);
            try
            {
                moved = MoveTransaction(entry.ToPath, restoreTo, "Reverted rename");
                break;
            }
            catch (IOException) when (File.Exists(restoreTo) && !IsSame(restoreTo, entry.ToPath))
            {
                originalStem = $"{Path.GetFileNameWithoutExtension(entry.FromPath)} ({attempt + 2})";
            }
        }

        if (moved is null || !File.Exists(restoreTo))
            throw new IOException("Undo did not produce the expected target file.");

        return entry with
        {
            FromPath = entry.ToPath,
            ToPath = restoreTo,
            At = DateTime.Now,
            RecoveryRecord = moved.RecoveryRecord,
            Paired = null,
        };
    }

    private CommitResult MoveTransaction(string sourcePath, string targetPath, string recoveryTitle, string? batchId = null)
    {
        var sidecarOutcomes = new List<MoveOutcome>();
        var movedSidecars = new List<SidecarCompanionFiles.SidecarMovePlan>();
        var primary = new MoveOutcome(sourcePath, targetPath, MoveStatus.Moved);
        RecoveryActionRecord? recoveryRecord = null;

        _fileSystem.Move(sourcePath, targetPath);
        ThrowIfMoveLeftNoFile(targetPath);

        try
        {
            foreach (var plan in SidecarCompanionFiles.EnumerateMovePlans(sourcePath, targetPath))
            {
                if (!_fileSystem.FileExists(plan.SourcePath))
                {
                    sidecarOutcomes.Add(new MoveOutcome(
                        plan.SourcePath,
                        plan.DestinationPath,
                        MoveStatus.SkippedMissing));
                    continue;
                }

                try
                {
                    _fileSystem.Move(plan.SourcePath, plan.DestinationPath);
                    movedSidecars.Add(plan);
                    sidecarOutcomes.Add(new MoveOutcome(
                        plan.SourcePath,
                        plan.DestinationPath,
                        MoveStatus.Moved));
                }
                catch (Exception ex) when (IsMoveFailure(ex))
                {
                    sidecarOutcomes.Add(new MoveOutcome(
                        plan.SourcePath,
                        plan.DestinationPath,
                        MoveStatus.Failed,
                        ex.Message));
                    throw;
                }
            }

            var recoverySidecars = movedSidecars
                .Select(plan => new RecoverySidecarMove(plan.SourcePath, plan.DestinationPath))
                .ToArray();
            recoveryRecord = _recoveryCenter.RecordRenameDurable(
                sourcePath,
                targetPath,
                recoveryTitle,
                $"{recoveryTitle} from {Path.GetFileName(sourcePath)} to {Path.GetFileName(targetPath)}.",
                recoverySidecars,
                batchId);
        }
        catch (Exception ex) when (IsMoveFailure(ex))
        {
            var rollbackFailed = false;
            for (var i = movedSidecars.Count - 1; i >= 0; i--)
            {
                var plan = movedSidecars[i];
                var outcomeIndex = sidecarOutcomes.FindIndex(outcome =>
                    outcome.SourcePath.Equals(plan.SourcePath, StringComparison.OrdinalIgnoreCase) &&
                    outcome.DestinationPath.Equals(plan.DestinationPath, StringComparison.OrdinalIgnoreCase));
                try
                {
                    _fileSystem.Move(plan.DestinationPath, plan.SourcePath);
                    sidecarOutcomes[outcomeIndex] = sidecarOutcomes[outcomeIndex] with { Status = MoveStatus.RolledBack };
                }
                catch (Exception rollbackEx) when (IsMoveFailure(rollbackEx))
                {
                    rollbackFailed = true;
                    sidecarOutcomes[outcomeIndex] = sidecarOutcomes[outcomeIndex] with
                    {
                        Status = MoveStatus.RollbackFailed,
                        Error = rollbackEx.Message,
                    };
                }
            }

            try
            {
                _fileSystem.Move(targetPath, sourcePath);
                primary = primary with { Status = MoveStatus.RolledBack };
            }
            catch (Exception rollbackEx) when (IsMoveFailure(rollbackEx))
            {
                rollbackFailed = true;
                primary = primary with { Status = MoveStatus.RollbackFailed, Error = rollbackEx.Message };
            }

            RecoveryActionRecord? partialRecord = null;
            if (rollbackFailed)
            {
                var primaryCurrentPath = _fileSystem.FileExists(sourcePath) ? sourcePath : targetPath;
                var remainingSidecars = movedSidecars
                    .Where(plan => _fileSystem.FileExists(plan.DestinationPath))
                    .Select(plan => new RecoverySidecarMove(plan.SourcePath, plan.DestinationPath))
                    .ToArray();
                partialRecord = _recoveryCenter.RecordPartialRename(
                    sourcePath,
                    primaryCurrentPath,
                    "One or more image or XMP moves could not be rolled back; the recorded paths require manual inspection.",
                    remainingSidecars);
            }

            var result = new CommitResult(
                sourcePath,
                _fileSystem.FileExists(sourcePath) ? sourcePath : targetPath,
                Changed: rollbackFailed,
                primary,
                sidecarOutcomes,
                partialRecord);
            var message = rollbackFailed
                ? "Rename left files in a partial state. Open Recovery Center before making further changes."
                : "Rename transaction could not be completed; all image and XMP moves were restored.";
            throw new RenameTransactionException(message, result, rollbackFailed, ex);
        }

        return new CommitResult(sourcePath, targetPath, Changed: true, primary, sidecarOutcomes, recoveryRecord);
    }

    private static CommitResult NoChange(string path)
        => new(
            path,
            path,
            Changed: false,
            new MoveOutcome(path, path, MoveStatus.NoChange),
            [],
            RecoveryRecord: null);

    private static bool IsMoveFailure(Exception ex)
        => ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException;
}

internal interface IRenameFileSystem
{
    bool FileExists(string path);
    void Move(string sourcePath, string destinationPath);
}

internal sealed class SystemRenameFileSystem : IRenameFileSystem
{
    public static SystemRenameFileSystem Instance { get; } = new();

    private SystemRenameFileSystem()
    {
    }

    public bool FileExists(string path) => File.Exists(path);

    public void Move(string sourcePath, string destinationPath)
        => File.Move(sourcePath, destinationPath, overwrite: false);
}
