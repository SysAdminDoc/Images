using System.IO;
using System.Windows;
using Images.Localization;

namespace Images.Services;

public sealed class RecycleBinDeleteService
{
    private readonly SettingsService _settings;
    private readonly Action<string> _sendToRecycleBin;
    private readonly Func<Window?, string, ConfirmDialog.ConfirmationResult> _confirmRecycleBinMove;
    private readonly DuplicateCleanupService _quarantine;
    private readonly RecoveryCenterService _recoveryCenter;

    public RecycleBinDeleteService(
        SettingsService settings,
        Action<string>? sendToRecycleBin = null,
        Func<Window?, string, ConfirmDialog.ConfirmationResult>? confirmRecycleBinMove = null,
        DuplicateCleanupService? quarantine = null,
        RecoveryCenterService? recoveryCenter = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _sendToRecycleBin = sendToRecycleBin ?? (path => ShellRecycleBin.Send(path));
        _confirmRecycleBinMove = confirmRecycleBinMove ?? ConfirmDialog.ConfirmRecycleBinMove;
        _quarantine = quarantine ?? new DuplicateCleanupService();
        _recoveryCenter = recoveryCenter ?? new RecoveryCenterService();
    }

    public RecycleBinDeleteResult Delete(string path, Window? owner = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return RecycleBinDeleteResult.Missing();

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
            _sendToRecycleBin(path);
            return RecycleBinDeleteResult.Deleted(Path.GetFileName(path));
        }
        catch (NoRecycleBinException)
        {
            return MoveToQuarantine(path);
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
