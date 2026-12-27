using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Images.Localization;
using Images.Services;
using Microsoft.Win32;

namespace Images;

public partial class BatchProcessorWindow : Window
{
    private readonly BatchProcessorService _batch = new();
    private readonly ObservableCollection<string> _sourceRows = [];
    private readonly ObservableCollection<BatchOperationRow> _operationRows = [];
    private readonly ObservableCollection<BatchPreviewItem> _previewRows = [];
    private readonly ObservableCollection<string> _resultRows = [];
    private readonly IReadOnlyList<BatchOperationOption> _operationOptions =
    [
        new(BatchOperationKinds.Resize, Strings.BatchOpResize, Strings.BatchOpMaxWidth, "2400", Strings.BatchOpMaxHeight, "2400"),
        new(BatchOperationKinds.Rotate, Strings.BatchOpRotate, Strings.BatchOpDegrees, "90", null, null),
        new(BatchOperationKinds.FlipHorizontal, Strings.BatchOpFlipHorizontal, null, null, null, null),
        new(BatchOperationKinds.FlipVertical, Strings.BatchOpFlipVertical, null, null, null, null),
        new(BatchOperationKinds.StripMetadata, Strings.BatchOpStripMetadata, Strings.BatchOpCategories, "all", null, null),
        new(BatchOperationKinds.RenamePattern, Strings.BatchOpRenamePattern, Strings.BatchOpPattern, "{name}-{index}", null, null),
        new(BatchOperationKinds.Script, Strings.MacroScript, Strings.MacroScriptLabel, "", null, null),
        new(BatchOperationKinds.ExportCopy, Strings.BatchOpExportCopy, Strings.BatchOpExtension, ".jpg", Strings.BatchOpQuality, "88")
    ];
    private readonly LosslessRepackService _repack = new(new RecoveryCenterService(), SettingsService.Instance);
    private string? _repackBatchId;
    private string? _outputFolder;
    private CancellationTokenSource? _batchCts;
    private bool _loadingPreset;

    public BatchProcessorWindow()
    {
        InitializeComponent();

        SourceList.ItemsSource = _sourceRows;
        OperationList.ItemsSource = _operationRows;
        OperationKindCombo.ItemsSource = _operationOptions;
        OperationKindCombo.SelectedIndex = 0;
        PreviewList.ItemsSource = _previewRows;
        ResultList.ItemsSource = _resultRows;
        PresetCombo.ItemsSource = BatchProcessorPreset.Defaults;
        PresetCombo.DisplayMemberPath = nameof(BatchProcessorPreset.Name);
        PresetCombo.SelectedIndex = 0;
        ApplyPreset(BatchProcessorPreset.Defaults[0]);

        SourceInitialized += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            WindowChrome.ApplyDarkCaption(hwnd);
        };
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        // Closing the window must stop the batch — it writes files, and
        // without this the run keeps producing output with no way to cancel.
        _batchCts?.Cancel();
        base.OnClosing(e);
    }

    public void AddSource(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return;

        try
        {
            var fullPath = Path.GetFullPath(path);
            if ((File.Exists(fullPath) || Directory.Exists(fullPath)) &&
                !_sourceRows.Contains(fullPath, StringComparer.OrdinalIgnoreCase))
            {
                _sourceRows.Add(fullPath);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            SetStatus(Strings.BatchCouldNotAddSource, BatchProcessorStatus.Warning);
        }
    }

    private void AddFilesButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = Strings.BatchAddFilesDialogTitle,
            Filter = SupportedImageFormats.OpenDialogFilter,
            Multiselect = true
        };

        if (dialog.ShowDialog(this) != true)
            return;

        foreach (var path in dialog.FileNames)
            AddSource(path);
        SetStatus(Strings.Format("BatchAddedSourceFilesFormat", dialog.FileNames.Length, Plural(dialog.FileNames.Length)), BatchProcessorStatus.Ready);
    }

    private void AddFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = PickFolder(Strings.BatchAddFolderDialogTitle);
        if (folder is null)
            return;

        AddSource(folder);
        SetStatus(Strings.BatchAddedSourceFolder, BatchProcessorStatus.Ready);
    }

    private void ClearSourcesButton_Click(object sender, RoutedEventArgs e)
    {
        _sourceRows.Clear();
        _previewRows.Clear();
        SetStatus(Strings.BatchSourcesCleared, BatchProcessorStatus.Ready);
    }

    private void ChooseOutputButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = PickFolder(Strings.BatchChooseOutputFolderDialogTitle);
        if (folder is null)
            return;

        _outputFolder = folder;
        OutputFolderText.Text = Strings.Format("BatchOutputFolderFormat", folder);
        OutputFolderText.ToolTip = folder;
    }

    private void PresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingPreset)
            return;
        if (PresetCombo.SelectedItem is BatchProcessorPreset preset)
            ApplyPreset(preset);
    }

    private void QualitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (QualityText is not null)
            QualityText.Text = ((int)Math.Round(e.NewValue)).ToString(CultureInfo.InvariantCulture);
        SettingsChanged(sender, e);
    }

    private void SettingsChanged(object sender, RoutedEventArgs e)
    {
        // XAML wires events before it sets properties, so the quality slider's Minimum="1"
        // raises ValueChanged while the controls further down the window don't exist yet.
        if (_loadingPreset || !IsInitialized)
            return;
        SyncLegacyControlsToOperations();
        PreviewSummaryText.Text = Strings.BatchSettingsChanged;
    }

    private async void PreviewButton_Click(object sender, RoutedEventArgs e)
        => await BuildPreviewAsync();

    private void CancelButton_Click(object sender, RoutedEventArgs e)
        => _batchCts?.Cancel();

    private async void RunButton_Click(object sender, RoutedEventArgs e)
    {
        var sources = CollectSourceFiles();
        if (sources.Count == 0)
        {
            SetStatus(Strings.BatchAddSourcesBeforeRunning, BatchProcessorStatus.Warning);
            return;
        }

        SetBusy(true);
        _resultRows.Clear();
        var preset = ReadPreset();
        var dryRun = DryRunCheckBox.IsChecked == true;
        SetStatus(Strings.Format("BatchRunningFormat", sources.Count, Plural(sources.Count)), BatchProcessorStatus.Busy);
        _batchCts = new CancellationTokenSource();

        var progress = new UiProgress<BatchProgressUpdate>(update =>
            SetStatus(Strings.Format("BatchProgressFormat", update.CompletedCount, update.TotalCount, update.FileName), BatchProcessorStatus.Busy));
        try
        {
            var token = _batchCts.Token;
            var result = await _batch.RunAsync(sources, preset, _outputFolder, dryRun, progress: progress, cancellationToken: token);
            foreach (var row in BuildResultRows(result.Items))
                _resultRows.Add(row);

            if (result.Canceled)
                SetStatus(
                    result.Items.Count == 0
                        ? Strings.BatchCanceled
                        : Strings.Format(nameof(Strings.BatchCanceledAfterFormat), result.SuccessCount, result.FailedCount),
                    BatchProcessorStatus.Warning);
            else
                SetStatus(
                    Strings.Format("BatchCompleteFormat", result.SuccessCount, result.FailedCount),
                    result.FailedCount == 0 ? BatchProcessorStatus.Ready : BatchProcessorStatus.Warning);
        }
        catch (OperationCanceledException)
        {
            SetStatus(Strings.BatchCanceled, BatchProcessorStatus.Warning);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var message = Strings.Format("BatchResultFailedFormat", Strings.BatchRunBatch, ex.Message);
            _resultRows.Add(message);
            SetStatus(message, BatchProcessorStatus.Error);
        }
        finally
        {
            progress.Finish();
            _batchCts?.Dispose();
            _batchCts = null;
            SetBusy(false);
        }
    }

    private async void WebGalleryButton_Click(object sender, RoutedEventArgs e)
    {
        var sources = CollectSourceFiles();
        if (sources.Count == 0)
        {
            SetStatus(Strings.BatchAddSourcesBeforeWebGallery, BatchProcessorStatus.Warning);
            return;
        }

        var folder = PickFolder(Strings.BatchWebGalleryFolderDialogTitle);
        if (folder is null)
            return;

        SetBusy(true);
        _resultRows.Clear();
        _batchCts = new CancellationTokenSource();
        var progress = new UiProgress<(int Done, int Total, string Name)>(update =>
            SetStatus(Strings.Format("BatchProgressFormat", update.Done, update.Total, update.Name), BatchProcessorStatus.Busy));
        try
        {
            var token = _batchCts.Token;
            var options = new WebGalleryOptions(new DirectoryInfo(folder).Name);
            var result = await Task.Run(() => WebGalleryService.Export(sources, folder, options, progress, token), token);
            _resultRows.Add(result.IndexPath);
            foreach (var failure in result.Failed)
                _resultRows.Add(Strings.Format("BatchResultFailedFormat", Path.GetFileName(failure.Source), failure.Message));

            SetStatus(
                result.Subfolder is { } subfolder
                    ? Strings.Format(nameof(Strings.BatchWebGalleryDoneInSubfolderFormat), result.Items.Count, result.Failed.Count, subfolder)
                    : Strings.Format("BatchWebGalleryDoneFormat", result.Items.Count, result.Failed.Count),
                result.Failed.Count == 0 ? BatchProcessorStatus.Ready : BatchProcessorStatus.Warning);
        }
        catch (OperationCanceledException)
        {
            SetStatus(Strings.BatchCanceled, BatchProcessorStatus.Warning);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var message = Strings.Format("BatchResultFailedFormat", Strings.BatchWebGallery, ex.Message);
            _resultRows.Add(message);
            SetStatus(message, BatchProcessorStatus.Error);
        }
        finally
        {
            progress.Finish();
            _batchCts?.Dispose();
            _batchCts = null;
            SetBusy(false);
        }
    }

    private async void RepackButton_Click(object sender, RoutedEventArgs e)
    {
        var sources = CollectSourceFiles();
        if (sources.Count == 0)
        {
            SetStatus(Strings.BatchAddSourcesBeforeRunning, BatchProcessorStatus.Warning);
            return;
        }

        SetBusy(true);
        _resultRows.Clear();
        _repackBatchId = null;
        RepackUndoButton.Visibility = Visibility.Collapsed;
        var options = new RepackOptions(RepackStripCheckBox.IsChecked == true, RepackProgressiveCheckBox.IsChecked == true);
        _batchCts = new CancellationTokenSource();
        var progress = new UiProgress<RepackProgress>(update =>
            SetStatus(Strings.Format(nameof(Strings.RepackProgressFormat), update.Completed, update.Total, update.FileName), BatchProcessorStatus.Busy));
        try
        {
            var token = _batchCts.Token;
            var result = await Task.Run(() => _repack.Repack(sources, options, progress, token), token);
            foreach (var row in BuildRepackRows(result.Files))
                _resultRows.Add(row);

            if (result.RepackedCount > 0 && _repack.CanUndo(result.BatchId))
            {
                _repackBatchId = result.BatchId;
                RepackUndoButton.Visibility = Visibility.Visible;
            }
            else if (result.RepackedCount > 0)
            {
                _resultRows.Add(Strings.RepackNoUndoNote);
            }

            var saved = LosslessRepackService.FormatBytes(result.BytesSaved);
            if (result.Canceled)
                SetStatus(Strings.Format(nameof(Strings.RepackCanceledFormat), result.Files.Count, sources.Count, result.RepackedCount, saved), BatchProcessorStatus.Warning);
            else
                SetStatus(
                    Strings.Format(nameof(Strings.RepackCompleteFormat), result.RepackedCount, result.Files.Count, saved),
                    result.Files.Any(file => file.Outcome is RepackOutcome.Failed or RepackOutcome.ToolMissing or RepackOutcome.PixelsChanged or RepackOutcome.WouldLoseMetadata)
                        ? BatchProcessorStatus.Warning
                        : BatchProcessorStatus.Ready);
        }
        catch (OperationCanceledException)
        {
            SetStatus(Strings.BatchCanceled, BatchProcessorStatus.Warning);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var message = Strings.Format("BatchResultFailedFormat", Strings.RepackRun, ex.Message);
            _resultRows.Add(message);
            SetStatus(message, BatchProcessorStatus.Error);
        }
        finally
        {
            progress.Finish();
            _batchCts?.Dispose();
            _batchCts = null;
            SetBusy(false);
        }
    }

    private async void RepackUndoButton_Click(object sender, RoutedEventArgs e)
    {
        if (_repackBatchId is not { } batchId)
            return;

        SetBusy(true);
        try
        {
            var (restored, failed) = await Task.Run(() => _repack.Undo(batchId));
            _repackBatchId = null;
            RepackUndoButton.Visibility = Visibility.Collapsed;
            SetStatus(
                failed == 0
                    ? Strings.Format(nameof(Strings.RepackUndoneFormat), restored)
                    : Strings.Format(nameof(Strings.RepackUndoPartlyFormat), restored, failed),
                failed == 0 ? BatchProcessorStatus.Ready : BatchProcessorStatus.Warning);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            SetStatus(Strings.Format("BatchResultFailedFormat", Strings.RepackUndo, ex.Message), BatchProcessorStatus.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    internal static IReadOnlyList<string> BuildRepackRows(IEnumerable<RepackFileResult> files)
        => files.Select(file =>
        {
            var name = Path.GetFileName(file.Path);
            return file.Outcome switch
            {
                RepackOutcome.Repacked => Strings.Format(
                    nameof(Strings.RepackResultRepackedFormat),
                    name,
                    LosslessRepackService.FormatBytes(file.BytesBefore),
                    LosslessRepackService.FormatBytes(file.BytesAfter),
                    LosslessRepackService.FormatBytes(file.BytesSaved)),
                RepackOutcome.NotSmaller => Strings.Format(nameof(Strings.RepackResultNotSmallerFormat), name),
                RepackOutcome.PixelsChanged => Strings.Format(nameof(Strings.RepackResultPixelsChangedFormat), name),
                RepackOutcome.Unsupported when file.Detail is null => Strings.Format(nameof(Strings.RepackResultUnsupportedFormat), name),
                _ => Strings.Format(nameof(Strings.RepackResultSkippedFormat), name, file.Detail ?? ""),
            };
        }).ToList();

    internal static IReadOnlyList<string> BuildResultRows(IEnumerable<MacroRunItemResult?> items)
    {
        var rows = new List<string>();
        foreach (var item in items)
        {
            if (item is null)
                continue;

            rows.Add(item.Success
                ? Strings.Format("BatchResultOkFormat", Path.GetFileName(item.SourcePath), item.FinalPath)
                : Strings.Format("BatchResultFailedFormat", Path.GetFileName(item.SourcePath), item.Error));
            foreach (var message in item.Messages)
                rows.Add("  " + message);
        }

        return rows;
    }

    private async Task BuildPreviewAsync()
    {
        var sources = CollectSourceFiles();
        if (sources.Count == 0)
        {
            SetStatus(Strings.BatchAddSourcesBeforePreview, BatchProcessorStatus.Warning);
            return;
        }

        SetBusy(true);
        SetStatus(Strings.BatchBuildingPreview, BatchProcessorStatus.Busy);
        _batchCts = new CancellationTokenSource();
        try
        {
            var preset = ReadPreset();
            var token = _batchCts.Token;
            var result = await Task.Run(() => _batch.BuildPreview(sources, preset, _outputFolder, token), token);
            _previewRows.Clear();
            foreach (var item in result.Items)
                _previewRows.Add(item);

            PreviewSummaryText.Text = Strings.Format("BatchPreviewSummaryFormat", result.Items.Count, Plural(result.Items.Count), result.FailedCount);
            SetStatus(Strings.BatchPreviewReady, BatchProcessorStatus.Ready);
        }
        catch (OperationCanceledException)
        {
            SetStatus(Strings.BatchCanceled, BatchProcessorStatus.Warning);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            SetStatus(Strings.Format("BatchResultFailedFormat", Strings.BatchBuildPreview, ex.Message), BatchProcessorStatus.Error);
        }
        finally
        {
            _batchCts?.Dispose();
            _batchCts = null;
            SetBusy(false);
        }
    }

    private void LoadPresetButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = Strings.BatchLoadPresetDialogTitle,
            Filter = $"{Strings.BatchPresetFilterLabel}|*.json|{Strings.BatchAllFilesFilterLabel}|*.*"
        };

        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            var json = BoundedTextFileReader.ReadUtf8(
                dialog.FileName,
                BoundedTextFileReader.MaxWorkflowImportBytes,
                "Batch preset");
            ApplyPreset(BatchProcessorService.ParsePreset(json));
            SetStatus(Strings.BatchPresetLoaded, BatchProcessorStatus.Ready);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or System.Text.Json.JsonException)
        {
            SetStatus(Strings.BatchCouldNotLoadPreset, BatchProcessorStatus.Error);
        }
    }

    private void SavePresetButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Title = Strings.BatchSavePresetDialogTitle,
            Filter = $"{Strings.BatchPresetFilterLabel}|*.json|{Strings.BatchAllFilesFilterLabel}|*.*",
            FileName = "images-batch-preset.json"
        };

        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            File.WriteAllText(dialog.FileName, BatchProcessorService.SerializePreset(ReadPreset()));
            SetStatus(Strings.BatchPresetSaved, BatchProcessorStatus.Ready);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            SetStatus(Strings.BatchCouldNotSavePreset, BatchProcessorStatus.Error);
        }
    }

    private void OperationKindCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (OperationKindCombo.SelectedItem is not BatchOperationOption option)
            return;

        SetOperationParameterControls(option);
    }

    private void AddOperationButton_Click(object sender, RoutedEventArgs e)
    {
        if (OperationKindCombo.SelectedItem is not BatchOperationOption option)
            return;

        if (option.Kind == BatchOperationKinds.Script && ScriptProblem(OperationParamOneBox.Text.Trim()) is { } problem)
        {
            SetStatus(problem, BatchProcessorStatus.Warning);
            return;
        }

        _operationRows.Add(new BatchOperationRow(CreateOperation(option)));
        PreviewSummaryText.Text = Strings.BatchSettingsChanged;
    }

    // A script step can name only a script that is turned on in Settings, the same as in a macro.
    private string? ScriptProblem(string name)
    {
        if (name.Length == 0)
            return Strings.ScriptRunNoScript;
        return _batch.Scripts.EnabledScripts().Contains(name, StringComparer.OrdinalIgnoreCase)
            ? null
            : Strings.Format(nameof(Strings.ScriptRunNotEnabledFormat), name);
    }

    private void MoveOperationUpButton_Click(object sender, RoutedEventArgs e)
    {
        var index = OperationList.SelectedIndex;
        if (index <= 0)
            return;

        _operationRows.Move(index, index - 1);
        OperationList.SelectedIndex = index - 1;
        PreviewSummaryText.Text = Strings.BatchSettingsChanged;
    }

    private void MoveOperationDownButton_Click(object sender, RoutedEventArgs e)
    {
        var index = OperationList.SelectedIndex;
        if (index < 0 || index >= _operationRows.Count - 1)
            return;

        _operationRows.Move(index, index + 1);
        OperationList.SelectedIndex = index + 1;
        PreviewSummaryText.Text = Strings.BatchSettingsChanged;
    }

    private void RemoveOperationButton_Click(object sender, RoutedEventArgs e)
    {
        var index = OperationList.SelectedIndex;
        if (index < 0 || index >= _operationRows.Count)
            return;

        _operationRows.RemoveAt(index);
        OperationList.SelectedIndex = Math.Min(index, _operationRows.Count - 1);
        PreviewSummaryText.Text = Strings.BatchSettingsChanged;
    }

    private void ApplyPreset(BatchProcessorPreset preset)
    {
        _loadingPreset = true;
        preset = BatchProcessorService.NormalizePreset(preset);
        PresetNameBox.Text = preset.Name;
        ExtensionBox.Text = preset.Extension;
        QualitySlider.Value = preset.Quality;
        QualityText.Text = preset.Quality.ToString(CultureInfo.InvariantCulture);
        MaxWidthBox.Text = preset.MaxWidth.ToString(CultureInfo.InvariantCulture);
        MaxHeightBox.Text = preset.MaxHeight.ToString(CultureInfo.InvariantCulture);
        var export = preset.Operations?.LastOrDefault(operation => operation.Kind == BatchOperationKinds.ExportCopy);
        KeepUnderBox.Text = export is not null && export.Parameters.TryGetValue("max-bytes", out var limit) &&
                            long.TryParse(limit, NumberStyles.Integer, CultureInfo.InvariantCulture, out var limitBytes) && limitBytes > 0
            ? ExportSizeLimit.Describe(limitBytes)
            : "";
        LoadOperations(preset.Operations ?? []);
        _loadingPreset = false;
        PreviewSummaryText.Text = Strings.BatchPresetReady;
    }

    private BatchProcessorPreset ReadPreset()
    {
        SyncLegacyControlsToOperations();
        return BatchProcessorService.NormalizePreset(new BatchProcessorPreset(
            PresetNameBox.Text,
            ExtensionBox.Text,
            (int)Math.Round(QualitySlider.Value),
            Math.Max(0, ParseInt(MaxWidthBox.Text)),
            Math.Max(0, ParseInt(MaxHeightBox.Text)),
            _operationRows.Select(row => row.Step).ToList()));
    }

    private void LoadOperations(IReadOnlyList<BatchOperationStep> operations)
    {
        _operationRows.Clear();
        foreach (var operation in operations)
            _operationRows.Add(new BatchOperationRow(operation));
    }

    private void SyncLegacyControlsToOperations()
    {
        if (_loadingPreset || _operationRows.Count == 0)
            return;

        var extension = RenameService.NormalizeExtension(ExtensionBox.Text);
        if (string.IsNullOrWhiteSpace(extension))
            extension = ".png";

        var quality = Math.Clamp((int)Math.Round(QualitySlider.Value), 1, 100);
        var maxWidth = Math.Max(0, ParseInt(MaxWidthBox.Text));
        var maxHeight = Math.Max(0, ParseInt(MaxHeightBox.Text));

        var exportParameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["extension"] = extension,
            ["quality"] = quality.ToString(CultureInfo.InvariantCulture)
        };
        if (ExportSizeLimit.TryParse(KeepUnderBox.Text, out var maxBytes) && maxBytes > 0)
            exportParameters["max-bytes"] = maxBytes.ToString(CultureInfo.InvariantCulture);
        UpsertOperation(BatchOperationKinds.ExportCopy, exportParameters, insertBeforeExport: false);

        var resizeIndex = FindOperationIndex(BatchOperationKinds.Resize);
        if (maxWidth > 0 || maxHeight > 0)
        {
            UpsertOperation(
                BatchOperationKinds.Resize,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["maxWidth"] = maxWidth.ToString(CultureInfo.InvariantCulture),
                    ["maxHeight"] = maxHeight.ToString(CultureInfo.InvariantCulture)
                },
                insertBeforeExport: true);
        }
        else if (resizeIndex >= 0)
        {
            _operationRows.RemoveAt(resizeIndex);
        }
    }

    private void UpsertOperation(string kind, IReadOnlyDictionary<string, string> parameters, bool insertBeforeExport)
    {
        var index = FindOperationIndex(kind);
        var row = new BatchOperationRow(new BatchOperationStep(kind, parameters));
        if (index >= 0)
        {
            _operationRows[index] = row;
            return;
        }

        if (!insertBeforeExport)
        {
            _operationRows.Add(row);
            return;
        }

        var exportIndex = FindOperationIndex(BatchOperationKinds.ExportCopy);
        if (exportIndex >= 0)
            _operationRows.Insert(exportIndex, row);
        else
            _operationRows.Add(row);
    }

    private int FindOperationIndex(string kind)
    {
        for (var i = 0; i < _operationRows.Count; i++)
        {
            if (string.Equals(_operationRows[i].Step.Kind, kind, StringComparison.OrdinalIgnoreCase))
                return i;
        }

        return -1;
    }

    private BatchOperationStep CreateOperation(BatchOperationOption option)
    {
        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        switch (option.Kind)
        {
            case BatchOperationKinds.Resize:
                parameters["maxWidth"] = string.IsNullOrWhiteSpace(OperationParamOneBox.Text) ? "2400" : OperationParamOneBox.Text.Trim();
                parameters["maxHeight"] = string.IsNullOrWhiteSpace(OperationParamTwoBox.Text) ? "2400" : OperationParamTwoBox.Text.Trim();
                break;
            case BatchOperationKinds.Rotate:
                parameters["degrees"] = string.IsNullOrWhiteSpace(OperationParamOneBox.Text) ? "90" : OperationParamOneBox.Text.Trim();
                break;
            case BatchOperationKinds.StripMetadata:
                parameters["categories"] = string.IsNullOrWhiteSpace(OperationParamOneBox.Text) ? "all" : OperationParamOneBox.Text.Trim();
                break;
            case BatchOperationKinds.RenamePattern:
                parameters["pattern"] = string.IsNullOrWhiteSpace(OperationParamOneBox.Text) ? "{name}-{index}" : OperationParamOneBox.Text.Trim();
                break;
            case BatchOperationKinds.Script:
                parameters["script"] = OperationParamOneBox.Text.Trim();
                break;
            case BatchOperationKinds.ExportCopy:
                parameters["extension"] = string.IsNullOrWhiteSpace(OperationParamOneBox.Text) ? ".jpg" : OperationParamOneBox.Text.Trim();
                parameters["quality"] = string.IsNullOrWhiteSpace(OperationParamTwoBox.Text) ? "88" : OperationParamTwoBox.Text.Trim();
                break;
        }

        return BatchProcessorService.NormalizePreset(new BatchProcessorPreset(
            "Operation",
            ExtensionBox.Text,
            (int)Math.Round(QualitySlider.Value),
            ParseInt(MaxWidthBox.Text),
            ParseInt(MaxHeightBox.Text),
            [new BatchOperationStep(option.Kind, parameters)])).Operations![0];
    }

    private void SetOperationParameterControls(BatchOperationOption option)
    {
        var hasOne = !string.IsNullOrWhiteSpace(option.ParameterOneLabel);
        var hasTwo = !string.IsNullOrWhiteSpace(option.ParameterTwoLabel);
        OperationParameterGrid.Visibility = hasOne || hasTwo ? Visibility.Visible : Visibility.Collapsed;

        OperationParamOneLabel.Visibility = hasOne ? Visibility.Visible : Visibility.Collapsed;
        OperationParamOneBox.Visibility = hasOne ? Visibility.Visible : Visibility.Collapsed;
        OperationParamOneLabel.Text = option.ParameterOneLabel ?? "";
        // A script step starts on the first script that is turned on, and the tip lists the rest.
        var enabledScripts = option.Kind == BatchOperationKinds.Script ? _batch.Scripts.EnabledScripts() : [];
        OperationParamOneBox.Text = option.Kind == BatchOperationKinds.Script
            ? enabledScripts.FirstOrDefault() ?? ""
            : option.ParameterOneDefault ?? "";
        OperationParamOneBox.ToolTip = enabledScripts.Count > 0 ? string.Join(Environment.NewLine, enabledScripts) : null;

        OperationParamTwoLabel.Visibility = hasTwo ? Visibility.Visible : Visibility.Collapsed;
        OperationParamTwoBox.Visibility = hasTwo ? Visibility.Visible : Visibility.Collapsed;
        OperationParamTwoLabel.Text = option.ParameterTwoLabel ?? "";
        OperationParamTwoBox.Text = option.ParameterTwoDefault ?? "";
    }

    private List<string> CollectSourceFiles()
    {
        var result = WorkflowSourceCollector.Collect(_sourceRows);
        foreach (var source in result.SkippedSources)
            _resultRows.Add(Strings.Format("BatchSkippedSourceFormat", source));
        return result.Files.ToList();
    }

    private void SetBusy(bool busy)
    {
        AddFilesButton.IsEnabled = !busy;
        AddFolderButton.IsEnabled = !busy;
        PreviewButton.IsEnabled = !busy;
        RunButton.IsEnabled = !busy;
        WebGalleryButton.IsEnabled = !busy;
        RepackButton.IsEnabled = !busy;
        RepackUndoButton.IsEnabled = !busy;
        RepackStripCheckBox.IsEnabled = !busy;
        RepackProgressiveCheckBox.IsEnabled = !busy;
        CancelButton.IsEnabled = busy;
        PresetCombo.IsEnabled = !busy;
        OperationKindCombo.IsEnabled = !busy;
        AddOperationButton.IsEnabled = !busy;
        MoveOperationUpButton.IsEnabled = !busy;
        MoveOperationDownButton.IsEnabled = !busy;
        RemoveOperationButton.IsEnabled = !busy;
    }

    private void SetStatus(string message, BatchProcessorStatus status)
    {
        StatusText.Text = message;
        StatusDot.ShowStatus(status switch
        {
            BatchProcessorStatus.Busy => "AccentBrush",
            BatchProcessorStatus.Warning => "YellowBrush",
            BatchProcessorStatus.Error => "RedBrush",
            _ => "GreenBrush"
        });
    }

    private static int ParseInt(string value)
        => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;

    private static string? PickFolder(string title)
    {
        var dialog = new OpenFolderDialog
        {
            Title = title
        };

        return dialog.ShowDialog() == true ? dialog.FolderName : null;
    }

    private static string Plural(int count) => count == 1 ? "" : "s";

    private sealed record BatchOperationOption(
        string Kind,
        string Name,
        string? ParameterOneLabel,
        string? ParameterOneDefault,
        string? ParameterTwoLabel,
        string? ParameterTwoDefault)
    {
        public override string ToString() => Name;
    }

    private sealed class BatchOperationRow(BatchOperationStep step)
    {
        public BatchOperationStep Step { get; } = step;
        public string Name => Step.Kind switch
        {
            BatchOperationKinds.Resize => Strings.BatchOpResize,
            BatchOperationKinds.Rotate => Strings.BatchOpRotate,
            BatchOperationKinds.FlipHorizontal => Strings.BatchOpFlipHorizontal,
            BatchOperationKinds.FlipVertical => Strings.BatchOpFlipVertical,
            BatchOperationKinds.StripMetadata => Strings.BatchOpStripMetadata,
            BatchOperationKinds.RenamePattern => Strings.BatchOpRenamePattern,
            BatchOperationKinds.Script => Strings.MacroScript,
            BatchOperationKinds.ExportCopy => Strings.BatchOpExportCopy,
            _ => Step.Kind
        };

        public string Summary => BatchProcessorService.DescribeOperation(Step);

        public override string ToString() => $"{Name}, {Summary}";
    }

    private enum BatchProcessorStatus
    {
        Ready,
        Busy,
        Warning,
        Error
    }
}
