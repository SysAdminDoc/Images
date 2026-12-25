using System.IO;
using Images.Localization;

namespace Images.Services;

/// <summary>
/// Deletes at once, without asking: the file goes to the Recycle Bin, or to quarantine where there
/// is none, and the caller offers Undo. The old "confirm-recycle" setting is no longer read.
/// </summary>
public sealed class RecycleBinDeleteService
{
    private readonly Func<IReadOnlyList<string>, IReadOnlyList<string?>> _sendToRecycleBin;
    private readonly DuplicateCleanupService _quarantine;
    private readonly RecoveryCenterService _recoveryCenter;

    /// <param name="sendToRecycleBin">Returns where the file went inside the Recycle Bin, when known.</param>
    /// <param name="sendAllToRecycleBin">Sends several files in one operation and says where each went.</param>
    public RecycleBinDeleteService(
        Func<string, string?>? sendToRecycleBin = null,
        DuplicateCleanupService? quarantine = null,
        RecoveryCenterService? recoveryCenter = null,
        Func<IReadOnlyList<string>, IReadOnlyList<string?>>? sendAllToRecycleBin = null)
    {
        _sendToRecycleBin = sendAllToRecycleBin ?? (sendToRecycleBin is null
            ? ShellRecycleBin.SendAll
            : paths => paths.Select(sendToRecycleBin).ToArray());
        _quarantine = quarantine ?? new DuplicateCleanupService();
        _recoveryCenter = recoveryCenter ?? new RecoveryCenterService();
    }

    /// <param name="batchId">Groups a quarantine record with others, so one Undo restores them all.</param>
    /// <param name="pairedPath">
    /// The other file of a RAW+JPEG pair. Both files and their sidecars go to the Recycle Bin in one
    /// operation, so Explorer's Undo Delete brings them all back, or to quarantine as one batch.
    /// </param>
    public RecycleBinDeleteResult Delete(string path, string? batchId = null, string? pairedPath = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return RecycleBinDeleteResult.Missing();

        string[] images = !string.IsNullOrWhiteSpace(pairedPath) && File.Exists(pairedPath) ? [path, pairedPath] : [path];
        var fileName = images.Length == 1
            ? Path.GetFileName(path)
            : Strings.Format(nameof(Strings.MainRawJpegPairNamesFormat), Path.GetFileName(path), Path.GetFileName(pairedPath));

        // Asked before the delete: afterwards there is no file to ask.
        var onlineOnly = images.Any(CloudFileState.IsOnlineOnly);
        try
        {
            string[] sent = images.Length == 1 ? images : [.. images, .. SidecarCompanionFiles.FindPairSidecars(path, images[1])];
            var recycledPaths = _sendToRecycleBin(sent);
            var recycled = sent.Select((file, index) => new RecycledFile(file, index < recycledPaths.Count ? recycledPaths[index] : null)).ToArray();
            return RecycleBinDeleteResult.Deleted(fileName, recycled[0].RecycledPath) with { Recycled = recycled, WasOnlineOnly = onlineOnly };
        }
        catch (NoRecycleBinException)
        {
            return images.Length == 1
                ? MoveToQuarantine(path, batchId)
                : MoveToQuarantine(images, fileName, batchId ?? Guid.NewGuid().ToString("N"));
        }
        catch (OperationCanceledException)
        {
            return RecycleBinDeleteResult.Canceled();
        }
        catch (Exception ex)
        {
            return RecycleBinDeleteResult.Failed(ex.Message);
        }
    }

    /// <summary>Files per shell call when many go at once.</summary>
    internal const int ChunkSize = 100;

    /// <summary>
    /// Sends many files to the Recycle Bin, one shell call per hundred files on the same drive: one
    /// at a time, the shell takes hours over a few thousand once the bin is large. Each file gets its
    /// own result, as from <see cref="Delete"/>. A chunk the shell turns down goes file by file, so
    /// one file it can't move, or a drive with no bin, never fails the rest.
    /// </summary>
    /// <param name="progress">Told how many files are done after each chunk.</param>
    /// <param name="cancellationToken">Checked between chunks; the files left are reported as canceled.</param>
    public IReadOnlyList<RecycleBinDeleteResult> DeleteMany(
        IReadOnlyList<string> paths,
        string? batchId = null,
        IProgress<int>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var results = new RecycleBinDeleteResult[paths.Count];
        var present = new List<int>();
        for (var i = 0; i < paths.Count; i++)
        {
            if (string.IsNullOrWhiteSpace(paths[i]) || !File.Exists(paths[i]))
                results[i] = RecycleBinDeleteResult.Missing();
            else
                present.Add(i);
        }

        var done = paths.Count - present.Count;
        var chunks = present
            .GroupBy(i => Path.GetPathRoot(Path.GetFullPath(paths[i])) ?? "", StringComparer.OrdinalIgnoreCase)
            .SelectMany(drive => drive.Chunk(ChunkSize));
        foreach (var chunk in chunks)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                foreach (var i in chunk)
                    results[i] = RecycleBinDeleteResult.Canceled();
                continue;
            }

            SendChunk(chunk, paths, results, batchId);
            done += chunk.Length;
            progress?.Report(done);
        }

        return results;
    }

    private void SendChunk(int[] chunk, IReadOnlyList<string> paths, RecycleBinDeleteResult[] results, string? batchId)
    {
        var files = chunk.Select(i => paths[i]).ToArray();
        // Asked before the delete: afterwards there is no file to ask.
        var onlineOnly = files.Select(CloudFileState.IsOnlineOnly).ToArray();
        RecycleBinDeleteResult Gone(int n, string? recycledPath) =>
            RecycleBinDeleteResult.Deleted(Path.GetFileName(files[n]), recycledPath)
                with { Recycled = [new RecycledFile(files[n], recycledPath)], WasOnlineOnly = onlineOnly[n] };

        try
        {
            var recycledPaths = _sendToRecycleBin(files);
            for (var n = 0; n < files.Length; n++)
                results[chunk[n]] = Gone(n, n < recycledPaths.Count ? recycledPaths[n] : null);
            return;
        }
        catch (OperationCanceledException) when (files.All(File.Exists))
        {
            foreach (var i in chunk)
                results[i] = RecycleBinDeleteResult.Canceled();
            return;
        }
        catch (Exception) when (files.Length > 1)
        {
            // Turned down as a whole. What already went stays gone, and the rest go one by one.
        }
        catch (Exception)
        {
            results[chunk[0]] = Delete(files[0], batchId);
            return;
        }

        for (var n = 0; n < files.Length; n++)
            results[chunk[n]] = File.Exists(files[n]) ? Delete(files[n], batchId) : Gone(n, null);
    }

    /// <summary>Adds what went to quarantine to a window's own summary of a batch delete.</summary>
    internal static string DescribeResult(string recycleSummary, int recycled, int quarantined, int failed)
    {
        if (quarantined == 0)
            return recycleSummary;

        var quarantineSummary = Strings.Format(
            nameof(Strings.DeleteQuarantinedCountFormat), quarantined, quarantined == 1 ? "" : "s");
        return recycled == 0 && failed == 0 ? quarantineSummary : recycleSummary + " " + quarantineSummary;
    }

    private RecycleBinDeleteResult MoveToQuarantine(string path, string? batchId)
    {
        var fileName = Path.GetFileName(path);
        DuplicateCleanupQuarantineResult result;
        try
        {
            result = _quarantine.Quarantine([path]);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return RecycleBinDeleteResult.QuarantineFailed(fileName, ex.Message);
        }

        if (result.MovedCount == 0)
        {
            return RecycleBinDeleteResult.QuarantineFailed(
                fileName,
                result.Failed.Count > 0 ? result.Failed[0].Error : "Quarantine storage is not available.");
        }

        var moved = result.Moved[0];
        var record = _recoveryCenter.RecordQuarantine(
            moved.SourcePath,
            moved.DestinationPath,
            Strings.DeleteQuarantineRecoveryTitle,
            Strings.Format(nameof(Strings.DeleteQuarantineRecoveryDetailFormat), fileName),
            moved.Sidecars,
            batchId);
        return RecycleBinDeleteResult.Quarantined(fileName, record.Id);
    }

    // Quarantine moves each picture's sidecars along with it. Either both files go, as one batch,
    // or neither does.
    private RecycleBinDeleteResult MoveToQuarantine(IReadOnlyList<string> images, string fileName, string batchId)
    {
        DuplicateCleanupQuarantineResult result;
        try
        {
            result = _quarantine.Quarantine(images);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return RecycleBinDeleteResult.QuarantineFailed(fileName, ex.Message);
        }

        var records = result.Moved
            .Select(moved => _recoveryCenter.RecordQuarantine(
                moved.SourcePath,
                moved.DestinationPath,
                Strings.DeleteQuarantineRecoveryTitle,
                Strings.Format(nameof(Strings.DeleteQuarantineRecoveryDetailFormat), Path.GetFileName(moved.SourcePath)),
                moved.Sidecars,
                batchId))
            .ToList();
        if (records.Count == images.Count)
            return RecycleBinDeleteResult.Quarantined(fileName, records[0].Id) with { BatchId = batchId };

        if (records.Count > 0)
            _recoveryCenter.RestoreBatch(batchId);
        return RecycleBinDeleteResult.QuarantineFailed(
            fileName,
            result.Failed.Count > 0 ? result.Failed[0].Error : "Quarantine storage is not available.");
    }
}

public enum RecycleBinDeleteStatus
{
    Deleted,

    /// <summary>The shell stopped the delete, for example when an elevation prompt was turned down.</summary>
    Canceled,
    Missing,
    Failed,

    /// <summary>There is no Recycle Bin for the file, so it was moved to quarantine.</summary>
    Quarantined,

    /// <summary>There is no Recycle Bin and quarantine didn't work either. The file is still in place.</summary>
    QuarantineFailed
}

/// <summary>A file sent to the Recycle Bin, and where it is there when the shell said.</summary>
public sealed record RecycledFile(string OriginalPath, string? RecycledPath);

/// <param name="RecycledPath">Where a recycled file is inside the Recycle Bin, so it can be put back.</param>
public readonly record struct RecycleBinDeleteResult(
    RecycleBinDeleteStatus Status,
    string? FileName = null,
    string? ErrorMessage = null,
    string? RecoveryRecordId = null,
    string? RecycledPath = null)
{
    /// <summary>Set when a RAW+JPEG pair went to quarantine: its records restore together.</summary>
    public string? BatchId { get; init; }

    /// <summary>
    /// Every file that went to the Recycle Bin and where it is there: the picture, its pair, then the
    /// pair's sidecars.
    /// </summary>
    public IReadOnlyList<RecycledFile>? Recycled { get; init; }

    /// <summary>
    /// The picture was an online-only cloud file. Windows keeps no copy of one in its own Recycle
    /// Bin, so it comes back from the provider's recycle bin and there is nothing here to undo.
    /// </summary>
    public bool WasOnlineOnly { get; init; }

    public static RecycleBinDeleteResult Deleted(string fileName, string? recycledPath = null) =>
        new(RecycleBinDeleteStatus.Deleted, fileName, RecycledPath: recycledPath);

    public static RecycleBinDeleteResult Canceled() =>
        new(RecycleBinDeleteStatus.Canceled);

    public static RecycleBinDeleteResult Missing() =>
        new(RecycleBinDeleteStatus.Missing);

    public static RecycleBinDeleteResult Failed(string errorMessage) =>
        new(RecycleBinDeleteStatus.Failed, ErrorMessage: errorMessage);

    public static RecycleBinDeleteResult Quarantined(string fileName, string recoveryRecordId) =>
        new(RecycleBinDeleteStatus.Quarantined, fileName, RecoveryRecordId: recoveryRecordId);

    public static RecycleBinDeleteResult QuarantineFailed(string fileName, string errorMessage) =>
        new(RecycleBinDeleteStatus.QuarantineFailed, fileName, errorMessage);
}
