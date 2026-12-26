using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Images.Localization;
using Images.Services;
using Images.ViewModels;
using Microsoft.Win32;

namespace Images;

public partial class ImportInboxWindow : Window
{
    private readonly ImportInboxService _inbox = new();
    private readonly PicasaImportService _picasaImport;
    private readonly GoogleTakeoutImportService _takeoutImport;
    private readonly RecycleBinDeleteService _deleteService;
    private readonly RecoveryCenterService _recoveryCenter;
    private readonly TimedUndo _statusUndo = new();
    private readonly ObservableCollection<ImportInboxRow> _rows = [];
    private readonly List<string> _sourceRoots = [];
    private CancellationTokenSource? _loadCancellation;
    private string? _destinationFolder;

    public ImportInboxWindow()
        : this(null, null)
    {
    }

    internal ImportInboxWindow(RecycleBinDeleteService? deleteService, RecoveryCenterService? recoveryCenter)
    {
        InitializeComponent();

        _deleteService = deleteService ?? new RecycleBinDeleteService();
        _recoveryCenter = recoveryCenter ?? new RecoveryCenterService();
        _picasaImport = new PicasaImportService(_recoveryCenter);
        _takeoutImport = new GoogleTakeoutImportService(_recoveryCenter);
        StatusUndoButton.DataContext = _statusUndo;
        InboxList.ItemsSource = _rows;
        UpdateCounts();
        SetDetail(null);

        SourceInitialized += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            WindowChrome.ApplyDarkCaption(hwnd);
        };
        Closed += (_, _) =>
        {
            _statusUndo.Expire();
            _loadCancellation?.Cancel();
            _loadCancellation?.Dispose();
        };
    }

    internal TimedUndo StatusUndo => _statusUndo;

    public void AddSource(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            var fullPath = Path.GetFullPath(path);
            if ((File.Exists(fullPath) || Directory.Exists(fullPath)) &&
                !_sourceRoots.Contains(fullPath, StringComparer.OrdinalIgnoreCase))
            {
                _sourceRoots.Add(fullPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            SetStatus(Strings.ImportInboxCouldNotAddSource, ImportInboxStatus.Warning);
        }
    }

    public async Task ReloadAsync()
    {
        if (_sourceRoots.Count == 0)
        {
            SetStatus(Strings.ImportInboxAddFolderBeforeRefresh, ImportInboxStatus.Warning);
            return;
        }

        _loadCancellation?.Cancel();
        _loadCancellation?.Dispose();
        _loadCancellation = new CancellationTokenSource();
        var cancellation = _loadCancellation;
        var token = cancellation.Token;
        var roots = _sourceRoots.ToArray();
        var destination = _destinationFolder;

        SetBusy(true);
        SetStatus(Strings.ImportInboxBuildingStatus, ImportInboxStatus.Busy);

        try
        {
            var result = await Task.Run(
                () => _inbox.BuildInbox(roots, destination, token),
                token);

            _rows.Clear();
            foreach (var item in result.Items)
                AddRow(ImportInboxRow.FromItem(item));

            if (_rows.Count > 0)
                InboxList.SelectedIndex = 0;
            else
                SetDetail(null);

            UpdateCounts();
            SetStatus(
                CloudFileState.WithNote(
                    Strings.Format(nameof(Strings.ImportInboxStagedResultFormat), result.SourceCount, Plural(result.SourceCount), result.DuplicateCount, Plural(result.DuplicateCount), result.DestinationDuplicateCount, Plural(result.DestinationDuplicateCount)),
                    result.LeftInCloudCount),
                result.SourceCount > 0 ? ImportInboxStatus.Ready : ImportInboxStatus.Warning);
        }
        catch (OperationCanceledException)
        {
            SetStatus(Strings.ImportInboxRefreshCanceled, ImportInboxStatus.Warning);
        }
        finally
        {
            if (ReferenceEquals(_loadCancellation, cancellation))
                _loadCancellation = null;
            SetBusy(false);
        }
    }

    private async void AddFilesButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = Strings.ImportInboxAddFilesDialogTitle,
            Filter = SupportedImageFormats.OpenDialogFilter,
            Multiselect = true
        };

        if (dialog.ShowDialog(this) != true)
            return;

        foreach (var path in dialog.FileNames)
            AddSource(path);
        await ReloadAsync();
    }

    private async void AddFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = PickFolder(Strings.ImportInboxAddFolderDialogTitle);
        if (folder is null)
            return;

        AddSource(folder);
        await ReloadAsync();
    }

    private async void ImportPicasaButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = PickFolder(Strings.ImportInboxImportPicasaDialogTitle);
        if (folder is null)
            return;

        SetBusy(true);
        SetStatus(Strings.ImportInboxImportingPicasa, ImportInboxStatus.Busy);
        PicasaImportSummary result;
        try
        {
            result = await Task.Run(() => _picasaImport.ImportFolder(folder));
        }
        catch (OperationCanceledException)
        {
            SetStatus(Strings.ImportInboxRefreshCanceled, ImportInboxStatus.Warning);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or System.Xml.XmlException)
        {
            SetStatus(ex.Message, ImportInboxStatus.Error);
            return;
        }
        finally
        {
            SetBusy(false);
        }

        if (result.Success)
        {
            AddSource(folder);
            await ReloadAsync();
        }

        SetStatus(
            result.BackupNote is { } note ? result.Message + " " + note : result.Message,
            result.Success ? ImportInboxStatus.Ready : ImportInboxStatus.Warning);
        if (result.BatchId is { } batchId)
            _statusUndo.Offer(() => _ = UndoPicasaImportAsync(batchId));
    }

    private async Task UndoPicasaImportAsync(string batchId)
    {
        SetBusy(true);
        (int Restored, int Failed) undone;
        try
        {
            undone = await Task.Run(() => _picasaImport.Undo(batchId));
        }
        finally
        {
            SetBusy(false);
        }

        await ReloadAsync();
        SetStatus(
            undone.Failed == 0
                ? Strings.Format(nameof(Strings.ImportInboxPicasaUndoneFormat), undone.Restored, Plural(undone.Restored))
                : Strings.Format(nameof(Strings.ImportInboxPicasaUndonePartialFormat), undone.Restored, Plural(undone.Restored), undone.Failed),
            undone.Failed == 0 ? ImportInboxStatus.Ready : ImportInboxStatus.Warning);
    }

    private async void ImportTakeoutButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = PickFolder(Strings.ImportInboxImportTakeoutDialogTitle);
        if (folder is null)
            return;

        SetBusy(true);
        SetStatus(Strings.ImportInboxReadingTakeout, ImportInboxStatus.Busy);
        TakeoutPlan plan;
        try
        {
            plan = await Task.Run(() => GoogleTakeoutImportService.Plan(folder));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            SetStatus(ex.Message, ImportInboxStatus.Error);
            return;
        }
        finally
        {
            SetBusy(false);
        }

        if (plan.Rows.Count == 0)
        {
            SetStatus(Strings.TakeoutNothingFound, ImportInboxStatus.Warning);
            return;
        }

        if (new TakeoutImportWindow(plan) { Owner = this }.ShowDialog() != true)
        {
            SetStatus(Strings.TakeoutImportCanceled, ImportInboxStatus.Ready);
            return;
        }

        await ApplyTakeoutAsync(plan, folder);
    }

    internal async Task ApplyTakeoutAsync(TakeoutPlan plan, string folder)
    {
        SetBusy(true);
        SetStatus(Strings.ImportInboxImportingTakeout, ImportInboxStatus.Busy);
        TakeoutImportResult result;
        try
        {
            result = await Task.Run(() => _takeoutImport.Apply(plan));
        }
        finally
        {
            SetBusy(false);
        }

        if (result.Written > 0)
        {
            AddSource(folder);
            await ReloadAsync();
        }

        SetStatus(
            result.BackupNote is { } note ? result.Message + " " + note : result.Message,
            result.Failed == 0 && result.Written > 0 ? ImportInboxStatus.Ready : ImportInboxStatus.Warning);
        if (result.BatchId is { } batchId)
            _statusUndo.Offer(() => _ = UndoTakeoutImportAsync(batchId));
    }

    private async Task UndoTakeoutImportAsync(string batchId)
    {
        SetBusy(true);
        (int Restored, int Failed) undone;
        try
        {
            undone = await Task.Run(() => _takeoutImport.Undo(batchId));
        }
        finally
        {
            SetBusy(false);
        }

        await ReloadAsync();
        SetStatus(
            undone.Failed == 0
                ? Strings.Format(nameof(Strings.TakeoutUndoneFormat), undone.Restored, Plural(undone.Restored))
                : Strings.Format(nameof(Strings.TakeoutUndonePartialFormat), undone.Restored, Plural(undone.Restored), undone.Failed),
            undone.Failed == 0 ? ImportInboxStatus.Ready : ImportInboxStatus.Warning);
    }

    private async void ChooseDestinationButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = PickFolder(Strings.ImportInboxChooseDestinationDialogTitle);
        if (folder is null)
            return;

        _destinationFolder = folder;
        DestinationText.Text = folder;
        DestinationText.ToolTip = folder;
        if (_sourceRoots.Count > 0)
            await ReloadAsync();
        else
            SetStatus(Strings.ImportInboxDestinationSelected, ImportInboxStatus.Ready);
    }

    private async void RefreshButton_Click(object sender, RoutedEventArgs e)
        => await ReloadAsync();

    private void InboxList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => SetDetail(SelectedRow);

    private void ApplyToIncludedButton_Click(object sender, RoutedEventArgs e)
    {
        var selected = SelectedRow;
        if (selected is null)
            return;

        foreach (var row in _rows.Where(row => row.IsIncluded && !ReferenceEquals(row, selected)))
        {
            row.TagsText = selected.TagsText;
            row.RatingValue = selected.RatingValue;
            row.WriteRating = selected.WriteRating;
            row.StripGps = selected.StripGps;
        }

        SetStatus(Strings.ImportInboxAppliedMetadata, ImportInboxStatus.Ready);
    }

    private async void RecycleSelectedButton_Click(object sender, RoutedEventArgs e) => await RecycleSelectedAsync();

    /// <summary>
    /// Sends the selected files to the Recycle Bin at once, a hundred per shell call on a thread of
    /// its own so the window keeps drawing, and offers Undo.
    /// </summary>
    internal async Task RecycleSelectedAsync()
    {
        var selected = InboxList.SelectedItems.OfType<ImportInboxRow>().ToList();
        if (selected.Count == 0)
        {
            SetStatus(Strings.ImportInboxSelectBeforeRecycling, ImportInboxStatus.Warning);
            return;
        }

        var batchId = Guid.NewGuid().ToString("N");
        var paths = selected.Select(row => row.Path).ToArray();
        var progress = new UiProgress<int>(done => SetStatus(
            Strings.Format(nameof(Strings.RecycleProgressFormat), done, paths.Length), ImportInboxStatus.Busy));
        SetBusy(true);
        SetStatus(Strings.Format(nameof(Strings.RecycleProgressFormat), 0, paths.Length), ImportInboxStatus.Busy);
        IReadOnlyList<RecycleBinDeleteResult> results;
        try
        {
            results = await StaWork.Run(() => _deleteService.DeleteMany(paths, batchId, progress), "Recycle Bin");
        }
        finally
        {
            progress.Finish();
            SetBusy(false);
        }

        var removed = new List<(int Index, ImportInboxRow Row)>();
        var deleted = 0;
        var quarantined = 0;
        var failed = 0;
        var canceled = false;
        for (var i = 0; i < selected.Count; i++)
        {
            var row = selected[i];
            var result = results[i];
            switch (result.Status)
            {
                case RecycleBinDeleteStatus.Deleted:
                    deleted++;
                    _recoveryCenter.RecordRecycleBin(
                        row.Path,
                        Strings.ImportInboxRecycleRecoveryReason,
                        Strings.Format(nameof(Strings.ImportInboxRecycleRecoveryDetailFormat), row.FileName),
                        result.RecycledPath,
                        batchId);
                    removed.Add((_rows.IndexOf(row), row));
                    _rows.Remove(row);
                    break;
                case RecycleBinDeleteStatus.Quarantined:
                    quarantined++;
                    removed.Add((_rows.IndexOf(row), row));
                    _rows.Remove(row);
                    break;
                case RecycleBinDeleteStatus.Canceled:
                    canceled = true;
                    break;
                default:
                    failed++;
                    break;
            }
        }

        UpdateCounts();
        if (_rows.Count == 0)
            SetDetail(null);
        if (canceled)
        {
            SetStatus(Strings.ImportInboxRecycleCanceled, ImportInboxStatus.Warning);
        }
        else
        {
            var status = failed == 0
                ? Strings.Format(nameof(Strings.ImportInboxRecycledFormat), deleted, Plural(deleted))
                : Strings.Format(nameof(Strings.ImportInboxRecycledPartialFormat), deleted, Plural(deleted), failed);
            SetStatus(
                RecycleBinDeleteService.DescribeResult(status, deleted, quarantined, failed),
                failed == 0 ? ImportInboxStatus.Ready : ImportInboxStatus.Warning);
        }

        if (removed.Count > 0)
            _statusUndo.Offer(() => UndoRecycle(batchId, removed));
    }

    private void UndoRecycle(string batchId, IReadOnlyList<(int Index, ImportInboxRow Row)> removed)
    {
        var result = _recoveryCenter.RestoreBatch(batchId);
        foreach (var (index, row) in removed.OrderBy(item => item.Index))
        {
            if (File.Exists(row.Path) && !_rows.Any(existing => string.Equals(existing.Path, row.Path, StringComparison.OrdinalIgnoreCase)))
                _rows.Insert(Math.Clamp(index, 0, _rows.Count), row);
        }

        UpdateCounts();
        SetStatus(result.Message, result.FailedCount == 0 ? ImportInboxStatus.Ready : ImportInboxStatus.Warning);
    }

    private async void ImportButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_destinationFolder))
        {
            SetStatus(Strings.ImportInboxChooseDestinationBeforeImporting, ImportInboxStatus.Warning);
            return;
        }

        var selected = _rows.Where(row => row.IsIncluded).ToList();
        if (selected.Count == 0)
        {
            SetStatus(Strings.ImportInboxCheckBeforeImporting, ImportInboxStatus.Warning);
            return;
        }

        var moveOriginals = MoveOriginalsCheckBox.IsChecked == true;
        var requests = selected
            .Select(row => new ImportInboxCommitRequest(
                row.Path,
                _destinationFolder,
                row.TagsText,
                row.WriteRating ? (int)Math.Round(row.RatingValue) : null,
                row.StripGps,
                moveOriginals))
            .ToList();

        SetBusy(true);
        SetStatus(Strings.Format(nameof(Strings.ImportInboxImportingFormat), requests.Count, Plural(requests.Count)), ImportInboxStatus.Busy);

        try
        {
            var result = await Task.Run(() => _inbox.Commit(requests));
            var importedSources = result.Imported
                .Select(item => item.SourcePath)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var row in _rows.Where(row => importedSources.Contains(row.Path)).ToList())
                _rows.Remove(row);

            UpdateCounts();
            if (_rows.Count == 0)
                SetDetail(null);

            var summary = result.FailedCount == 0
                ? Strings.Format(nameof(Strings.ImportInboxImportedFormat), result.ImportedCount, Plural(result.ImportedCount))
                : Strings.Format(nameof(Strings.ImportInboxImportedPartialFormat), result.ImportedCount, Plural(result.ImportedCount), result.FailedCount);
            SetStatus(
                result.BackupNote is { } note ? summary + " " + note : summary,
                result.FailedCount == 0 ? ImportInboxStatus.Ready : ImportInboxStatus.Warning);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SetStatus(ex.Message, ImportInboxStatus.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private ImportInboxRow? SelectedRow => InboxList.SelectedItem as ImportInboxRow;

    private void AddRow(ImportInboxRow row)
    {
        row.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(ImportInboxRow.IsIncluded))
                UpdateCounts();
        };
        _rows.Add(row);
    }

    private void SetDetail(ImportInboxRow? row)
    {
        DetailTitle.Text = row?.FileName ?? Strings.ImportInboxNoFileSelected;
        DetailSubtitle.Text = row?.StatusText ?? Strings.ImportInboxNoFileSelectedHint;
        DetailSubtitle.ToolTip = row?.Path;
        MetadataEditorPanel.DataContext = row;
        TagsBox.DataContext = row;
        RatingSlider.DataContext = row;
        WriteRatingCheckBox.DataContext = row;
        StripGpsCheckBox.DataContext = row;
        SetImagePreview(row?.Path);
    }

    private void SetImagePreview(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            PreviewImage.Source = null;
            PreviewImage.Tag = null;
            return;
        }

        PreviewImage.Source = null;
        PreviewImage.ToolTip = path;
        PreviewImage.Tag = path;
        _ = LoadImagePreviewAsync(path);
    }

    private async Task LoadImagePreviewAsync(string path)
    {
        try
        {
            var source = await Task.Run(() => ImageLoader.LoadListPreview(path));
            if (!string.Equals(PreviewImage.Tag as string, path, StringComparison.OrdinalIgnoreCase))
                return;

            PreviewImage.Source = source;
            PreviewImage.ToolTip = path;
        }
        catch
        {
            if (!string.Equals(PreviewImage.Tag as string, path, StringComparison.OrdinalIgnoreCase))
                return;

            PreviewImage.Source = null;
            PreviewImage.ToolTip = Strings.ImportInboxPreviewUnavailable;
        }
    }

    internal void SetBusy(bool busy)
    {
        AddFilesButton.IsEnabled = !busy;
        AddFolderButton.IsEnabled = !busy;
        ImportPicasaButton.IsEnabled = !busy;
        ImportTakeoutButton.IsEnabled = !busy;
        ChooseDestinationButton.IsEnabled = !busy;
        RefreshButton.IsEnabled = !busy;
        InboxList.IsEnabled = !busy;
        ImportButton.IsEnabled = !busy;
        RecycleSelectedButton.IsEnabled = !busy;
        ApplyToIncludedButton.IsEnabled = !busy;
    }

    private void UpdateCounts()
    {
        var included = _rows.Count(row => row.IsIncluded);
        InboxCountText.Text = _rows.Count.ToString(CultureInfo.InvariantCulture);
        ImportSummaryText.Text = _rows.Count == 0
            ? Strings.ImportInboxAddFilesBegin
            : Strings.Format(nameof(Strings.ImportInboxIncludedSummaryFormat), included, _rows.Count, Plural(_rows.Count));
    }

    private void SetStatus(string message, ImportInboxStatus status)
    {
        _statusUndo.Expire();
        StatusText.Text = message;
        StatusDot.ShowStatus(status switch
        {
            ImportInboxStatus.Busy => "AccentBrush",
            ImportInboxStatus.Warning => "YellowBrush",
            ImportInboxStatus.Error => "RedBrush",
            _ => "GreenBrush"
        });
    }

    private static string? PickFolder(string title)
    {
        var dialog = new OpenFolderDialog
        {
            Title = title
        };

        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }

    private static string Plural(int count) => count == 1 ? "" : "s";

    private enum ImportInboxStatus
    {
        Ready,
        Busy,
        Warning,
        Error
    }

    private sealed class ImportInboxRow : ObservableObject
    {
        private bool _isIncluded;
        private string _tagsText = "";
        private double _ratingValue;
        private bool _writeRating;
        private bool _stripGps = true;

        public required string Path { get; init; }
        public required string FileName { get; init; }
        public required string StatusText { get; init; }
        public required string SizeText { get; init; }

        public override string ToString() => $"{FileName}, {StatusText}";

        public bool IsIncluded
        {
            get => _isIncluded;
            set => Set(ref _isIncluded, value);
        }

        public string TagsText
        {
            get => _tagsText;
            set => Set(ref _tagsText, value);
        }

        public double RatingValue
        {
            get => _ratingValue;
            set
            {
                if (Set(ref _ratingValue, Math.Clamp(Math.Round(value), -1, 5)))
                    Raise(nameof(RatingText));
            }
        }

        public bool WriteRating
        {
            get => _writeRating;
            set => Set(ref _writeRating, value);
        }

        public bool StripGps
        {
            get => _stripGps;
            set => Set(ref _stripGps, value);
        }

        public string RatingText => RatingValue < 0
            ? Strings.ImportInboxRejectedText
            : Strings.Format(nameof(Strings.ImportInboxStarFormat), $"{RatingValue:0}", Math.Abs(RatingValue - 1) < 0.1 ? "" : "s");

        public static ImportInboxRow FromItem(ImportInboxItem item)
        {
            return new ImportInboxRow
            {
                Path = item.Path,
                FileName = item.FileName,
                StatusText = item.StatusText,
                SizeText = item.SizeText,
                IsIncluded = !item.IsDuplicateInDestination && (!item.IsDuplicateInInbox || item.DuplicateOrdinal == 1)
            };
        }
    }
}
