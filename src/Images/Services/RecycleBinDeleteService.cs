using System.IO;
using System.Windows;
using Images.Localization;

namespace Images.Services;

public sealed class RecycleBinDeleteService
{
    private readonly SettingsService _settings;
    private readonly Action<IReadOnlyList<string>> _sendToRecycleBin;
    private readonly Func<Window?, string, ConfirmDialog.ConfirmationResult> _confirmRecycleBinMove;
    private readonly DuplicateCleanupService _quarantine;
    private readonly RecoveryCenterService _recoveryCenter;

    public RecycleBinDeleteService(
        SettingsService settings,
        Action<string>? sendToRecycleBin = null,
        Func<Window?, string, ConfirmDialog.ConfirmationResult>? confirmRecycleBinMove = null,
        DuplicateCleanupService? quarantine = null,
        RecoveryCenterService? recoveryCenter = null,
        Action<IReadOnlyList<string>>? sendAllToRecycleBin = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _sendToRecycleBin = sendAllToRecycleBin ?? (sendToRecycleBin is null
            ? paths => ShellRecycleBin.SendAll(paths)
            : paths =>
            {
                foreach (var path in paths)
                    sendToRecycleBin(path);
            });
        _confirmRecycleBinMove = confirmRecycleBinMove ?? ConfirmDialog.ConfirmRecycleBinMove;
        _quarantine = quarantine ?? new DuplicateCleanupService();
        _recoveryCenter = recoveryCenter ?? new RecoveryCenterService();
    }

    /// <param name="pairedPath">
    /// The other file of a RAW+JPEG pair. After one confirmation both files and their sidecars go to
    /// the Recycle Bin in one operation, or to quarantine as one batch that can be restored at once.
    /// </param>
    public RecycleBinDeleteResult Delete(string path, Window? owner = null, string? pairedPath = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return RecycleBinDeleteResult.Missing();

        string[] images = !string.IsNullOrWhiteSpace(pairedPath) && File.Exists(pairedPath) ? [path, pairedPath] : [path];
        var fileName = images.Length == 1
            ? Path.GetFileName(path)
            : Strings.Format(nameof(Strings.MainRawJpegPairNamesFormat), Path.GetFileName(path), Path.GetFileName(pairedPath));

        if (_settings.GetBool(Keys.ConfirmRecycleBinDelete, true))
        {
            var confirmation = _confirmRecycleBinMove(owner, path);
            if (!confirmation.Confirmed)
                return RecycleBinDeleteResult.Canceled();

            if (confirmation.DoNotAskAgain)
                _settings.SetBool(Keys.ConfirmRecycleBinDelete, false);
        }

        try
        {
            _sendToRecycleBin(images.Length == 1 ? images : [.. images, .. SidecarCompanionFiles.FindPairSidecars(path, images[1])]);
            return RecycleBinDeleteResult.Deleted(fileName);
        }
        catch (NoRecycleBinException)
        {
            return images.Length == 1 ? MoveToQuarantine(path) : MoveToQuarantine(images, fileName);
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

    /// <summary>Adds what went to quarantine to a window's own summary of a batch delete.</summary>
    internal static string DescribeResult(string recycleSummary, int recycled, int quarantined, int failed)
    {
        if (quarantined == 0)
            return recycleSummary;

        var quarantineSummary = Strings.Format(
            nameof(Strings.DeleteQuarantinedCountFormat), quarantined, quarantined == 1 ? "" : "s");
        return recycled == 0 && failed == 0 ? quarantineSummary : recycleSummary + " " + quarantineSummary;
    }

    private RecycleBinDeleteResult MoveToQuarantine(string path)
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
            moved.Sidecars);
        return RecycleBinDeleteResult.Quarantined(fileName, record.Id);
    }

    // Quarantine moves each picture's sidecars along with it. Either both files go, as one batch,
    // or neither does.
    private RecycleBinDeleteResult MoveToQuarantine(IReadOnlyList<string> images, string fileName)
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

        var batchId = Guid.NewGuid().ToString("N");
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
    Canceled,
    Missing,
    Failed,

    /// <summary>There is no Recycle Bin for the file, so it was moved to quarantine.</summary>
    Quarantined,

    /// <summary>There is no Recycle Bin and quarantine didn't work either. The file is still in place.</summary>
    QuarantineFailed
}

public readonly record struct RecycleBinDeleteResult(
    RecycleBinDeleteStatus Status,
    string? FileName = null,
    string? ErrorMessage = null,
    string? RecoveryRecordId = null)
{
    /// <summary>Set when a RAW+JPEG pair went to quarantine: its records restore together.</summary>
    public string? BatchId { get; init; }

    public static RecycleBinDeleteResult Deleted(string fileName) =>
        new(RecycleBinDeleteStatus.Deleted, fileName);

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
