using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Images.Localization;
using Images.Services;

namespace Images;

public partial class RecoveryCenterWindow : Window
{
    private readonly RecoveryCenterService _recoveryCenter;
    private readonly Action<IReadOnlyList<string>> _refreshCatalog;
    private readonly Func<string, RecycleBinDeleteResult> _discard;
    private readonly ObservableCollection<RecoveryActionRecord> _records = [];

    // The kept backup whose name the box shows, so a refresh doesn't undo what the user typed.
    private string? _leftoverNameRecordId;

    public RecoveryCenterWindow()
        : this(null)
    {
    }

    /// <param name="refreshCatalog">Tells the catalog about files put back, so its map shows the location they hold now.</param>
    /// <param name="discard">Sends a kept backup the user discards to the Recycle Bin, or to quarantine where there is none.</param>
    internal RecoveryCenterWindow(
        RecoveryCenterService? recoveryCenter,
        Action<IReadOnlyList<string>>? refreshCatalog = null,
        Func<string, RecycleBinDeleteResult>? discard = null)
    {
        _recoveryCenter = recoveryCenter ?? new RecoveryCenterService();
        _refreshCatalog = refreshCatalog ?? MetadataWriteService.RefreshCatalogAfterRestore;
        _discard = discard ?? (path => new RecycleBinDeleteService(recoveryCenter: _recoveryCenter).Delete(path));
        InitializeComponent();

        RecordsList.ItemsSource = _records;
        RulesText.Text = _recoveryCenter.CleanupRulesText;
        RefreshRecords();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            WindowChrome.ApplyDarkCaption(hwnd);
        };
    }

    private RecoveryActionRecord? SelectedRecord => RecordsList.SelectedItem as RecoveryActionRecord;

    private void RefreshButton_Click(object sender, RoutedEventArgs e)
        => RefreshRecords();

    private void RecordsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => RenderSelectedRecord();

    private void RevealButton_Click(object sender, RoutedEventArgs e)
    {
        var record = SelectedRecord;
        if (record is null)
        {
            SetStatus(Strings.RecoveryCenterSelectRecordFirst, RecoveryStatus.Warning);
            return;
        }

        var path = _recoveryCenter.ResolveRevealPath(record.Id);
        if (string.IsNullOrWhiteSpace(path))
        {
            SetStatus(Strings.RecoveryCenterNoRevealPath, RecoveryStatus.Warning);
            return;
        }

        try
        {
            ShellIntegration.RevealPathInExplorer(path);
            SetStatus(Strings.RecoveryCenterRevealOpened, RecoveryStatus.Ready);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            SetStatus(Strings.Format(nameof(Strings.RecoveryCenterRevealFailedFormat), ex.Message), RecoveryStatus.Error);
        }
    }

    private async void RestoreButton_Click(object sender, RoutedEventArgs e)
        => await RestoreSelectedAsync();

    private async void RestoreBatchButton_Click(object sender, RoutedEventArgs e)
        => await RestoreSelectedBatchAsync();

    private async void DiscardButton_Click(object sender, RoutedEventArgs e)
        => await DiscardSelectedAsync();

    /// <summary>Puts the selected record back off the window's thread; V140-134: the catalog follows at once.</summary>
    internal async Task RestoreSelectedAsync()
    {
        var record = SelectedRecord;
        if (record is null)
        {
            SetStatus(Strings.RecoveryCenterSelectRestorableFirst, RecoveryStatus.Warning);
            return;
        }

        // A kept backup goes back under the name in the box.
        var leftoverName = record.Kind == RecoveryOperationKind.LeftoverBackup ? LeftoverNameBox.Text : null;
        RestoreButton.IsEnabled = false;
        RestoreBatchButton.IsEnabled = false;
        var result = await Task.Run(() =>
        {
            var restored = leftoverName is null
                ? _recoveryCenter.Restore(record.Id)
                : _recoveryCenter.RestoreLeftoverBackup(record.Id, leftoverName);
            if (restored is { Status: RecoveryRestoreStatus.Restored, Record: { Kind: RecoveryOperationKind.Writeback } written })
                _refreshCatalog([written.OriginalPath]);
            return restored;
        });
        RestoreBatchButton.IsEnabled = true;
        if (!string.IsNullOrWhiteSpace(result.RestoredPath))
            ShellChangeNotificationService.NotifyFileUpdated(result.RestoredPath);

        RefreshRecords(result.Record?.Id ?? record.Id);
        SetStatus(
            result.Message,
            result.Status == RecoveryRestoreStatus.Restored || result.Status == RecoveryRestoreStatus.AlreadyRestored
                ? RecoveryStatus.Ready
                : result.Status == RecoveryRestoreStatus.Failed
                    ? RecoveryStatus.Error
                    : RecoveryStatus.Warning);
    }

    internal async Task RestoreSelectedBatchAsync()
    {
        if (SelectedRecord is not { BatchId: { } batchId } record)
            return;

        RestoreButton.IsEnabled = false;
        RestoreBatchButton.IsEnabled = false;
        var result = await Task.Run(() =>
        {
            var written = _recoveryCenter.ListRestorableBatch(batchId)
                .Where(item => item.Kind == RecoveryOperationKind.Writeback)
                .Select(item => item.OriginalPath)
                .ToList();
            var restored = _recoveryCenter.RestoreBatch(batchId);
            _refreshCatalog(written);
            return restored;
        });
        RestoreBatchButton.IsEnabled = true;
        RefreshRecords(record.Id);
        SetStatus(result.Message, result.FailedCount == 0 ? RecoveryStatus.Ready : RecoveryStatus.Warning);
    }

    /// <summary>Discards the selected kept backup off the window's thread. It can still come back from its own record.</summary>
    internal async Task DiscardSelectedAsync()
    {
        if (SelectedRecord is not { Kind: RecoveryOperationKind.LeftoverBackup, CanRestoreNow: true } record)
        {
            SetStatus(Strings.RecoveryCenterSelectRestorableFirst, RecoveryStatus.Warning);
            return;
        }

        RestoreButton.IsEnabled = false;
        DiscardButton.IsEnabled = false;
        var result = await Task.Run(() => _recoveryCenter.DiscardLeftoverBackup(record.Id, _discard));
        DiscardButton.IsEnabled = true;
        RefreshRecords(result.Record?.Id ?? record.Id);
        SetStatus(
            result.Message,
            result.Status == RecoveryRestoreStatus.Discarded
                ? RecoveryStatus.Ready
                : result.Status == RecoveryRestoreStatus.Failed
                    ? RecoveryStatus.Error
                    : RecoveryStatus.Warning);
    }

    private void RefreshRecords(string? selectId = null)
    {
        selectId ??= SelectedRecord?.Id;
        _records.Clear();
        foreach (var record in _recoveryCenter.ListRecent())
            _records.Add(record);

        RecordCountText.Text = _records.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (!string.IsNullOrWhiteSpace(selectId))
        {
            var match = _records.FirstOrDefault(record => record.Id.Equals(selectId, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
                RecordsList.SelectedItem = match;
        }

        if (RecordsList.SelectedItem is null && _records.Count > 0)
            RecordsList.SelectedIndex = 0;

        RenderSelectedRecord();
        SetStatus(_records.Count == 0 ? Strings.RecoveryCenterNoRecordsYet : Strings.RecoveryCenterRefreshed, RecoveryStatus.Ready);
    }

    private void RenderSelectedRecord()
    {
        var record = SelectedRecord;
        var hasRecord = record is not null;
        EmptyState.Visibility = hasRecord ? Visibility.Collapsed : Visibility.Visible;
        DetailPanel.Visibility = hasRecord ? Visibility.Visible : Visibility.Collapsed;
        RevealButton.IsEnabled = hasRecord;
        RestoreButton.IsEnabled = record?.CanRestoreNow == true;
        RestoreBatchButton.Visibility = record?.BatchId is { } batchId && _recoveryCenter.ListRestorableBatch(batchId).Count > 1
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (record is null)
            return;

        DetailTitle.Text = record.Title;
        DetailDescription.Text = record.Description;
        KindText.Text = record.KindText;
        CreatedText.Text = record.CreatedText;
        StatusValueText.Text = record.RestoreStateText;
        OriginalPathText.Text = string.IsNullOrWhiteSpace(record.OriginalPath) ? Strings.RecoveryCenterNotRecorded : record.OriginalPath;
        CurrentPathText.Text = string.IsNullOrWhiteSpace(record.CurrentPath) ? Strings.RecoveryCenterNotRecorded : record.CurrentPath;
        RestoreHintText.Text = record.RestoreHint;
        ExpirationText.Text = record.ExpirationText;
        SidecarsList.ItemsSource = record.Sidecars;
        SidecarsPanel.Visibility = record.Sidecars.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        var leftover = record is { Kind: RecoveryOperationKind.LeftoverBackup, CanRestoreNow: true };
        LeftoverPanel.Visibility = leftover ? Visibility.Visible : Visibility.Collapsed;
        if (leftover && _leftoverNameRecordId != record.Id)
        {
            LeftoverNameBox.Text = Path.GetFileName(record.OriginalPath);
            _leftoverNameRecordId = record.Id;
        }
    }

    private void SetStatus(string message, RecoveryStatus status)
    {
        StatusText.Text = message;
        StatusDot.ShowStatus(status switch
        {
            RecoveryStatus.Warning => "YellowBrush",
            RecoveryStatus.Error => "RedBrush",
            _ => "GreenBrush"
        });
    }

    private enum RecoveryStatus
    {
        Ready,
        Warning,
        Error
    }
}
