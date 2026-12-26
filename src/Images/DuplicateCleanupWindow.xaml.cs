using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Images.Localization;
using Images.Services;
using Images.ViewModels;
using Microsoft.Win32;

namespace Images;

public sealed record DuplicateCompareRequestedEventArgs(string PrimaryPath, string SecondaryPath);

public partial class DuplicateCleanupWindow : Window
{
    private readonly DuplicateCleanupService _cleanupService;
    private readonly RecycleBinDeleteService _deleteService;
    private readonly RecoveryCenterService _recoveryCenter;
    private readonly SettingsService _settings;
    private readonly ObservableCollection<string> _scanFolders = [];
    private readonly ObservableCollection<string> _referenceFolders = [];
    private readonly ObservableCollection<DuplicateCleanupFinding> _findings = [];
    private readonly ObservableCollection<DuplicateKeepRuleRow> _ruleRows = [];
    private DuplicateCleanupPlan _plan = new([], []);
    private bool _isReviewing;
    private bool _isUpdatingFindings;
    private string? _undoBatchId;
    private CancellationTokenSource? _scanCancellation;
    private bool _recycling;

    public event EventHandler<DuplicateCompareRequestedEventArgs>? CompareRequested;

    public DuplicateCleanupWindow()
        : this(null)
    {
    }

    internal DuplicateCleanupWindow(
        RecoveryCenterService? recoveryCenter,
        SettingsService? settings = null,
        DuplicateCleanupService? cleanupService = null)
    {
        _recoveryCenter = recoveryCenter ?? new RecoveryCenterService();
        _settings = settings ?? SettingsService.Instance;
        _cleanupService = cleanupService ?? new DuplicateCleanupService();
        _deleteService = new RecycleBinDeleteService();
        InitializeComponent();

        ScanFoldersList.ItemsSource = _scanFolders;
        ReferenceFoldersList.ItemsSource = _referenceFolders;
        FindingsList.ItemsSource = _findings;
        RulesList.ItemsSource = _ruleRows;
        LoadRuleRows(DuplicateKeepRules.Load(_settings));
        UpdateFindingCount();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            WindowChrome.ApplyDarkCaption(hwnd);
        };
        Closed += (_, _) => { _scanCancellation?.Cancel(); _scanCancellation?.Dispose(); };
    }

    public void AddScanFolder(string folder)
    {
        if (TryNormalizeFolder(folder, out var normalized) &&
            !_scanFolders.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            _scanFolders.Add(normalized);
            SetStatus(Strings.Format(nameof(Strings.DuplicateCleanupAddedScanFolderFormat), normalized), CleanupStatus.Ready);
        }
    }

    private void AddReferenceFolder(string folder)
    {
        if (TryNormalizeFolder(folder, out var normalized) &&
            !_referenceFolders.Contains(normalized, StringComparer.OrdinalIgnoreCase))
        {
            _referenceFolders.Add(normalized);
            SetStatus(Strings.Format(nameof(Strings.DuplicateCleanupAddedReferenceFolderFormat), normalized), CleanupStatus.Ready);
        }
    }

    private void AddFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = PickFolder(Strings.DuplicateCleanupAddFolderDialogTitle);
        if (folder is not null)
            AddScanFolder(folder);
    }

    private void AddReferenceFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = PickFolder(Strings.DuplicateCleanupAddReferenceFolderDialogTitle);
        if (folder is not null)
            AddReferenceFolder(folder);
    }

    private async void ScanButton_Click(object sender, RoutedEventArgs e)
    {
        if (_scanFolders.Count == 0)
        {
            SetStatus(Strings.DuplicateCleanupAddFolderBeforeScanning, CleanupStatus.Warning);
            return;
        }

        _scanCancellation?.Cancel();
        _scanCancellation?.Dispose();
        _scanCancellation = new CancellationTokenSource();
        var scanCancellation = _scanCancellation;
        var token = _scanCancellation.Token;
        var folders = _scanFolders.ToArray();
        var references = _referenceFolders.ToArray();
        var threshold = (int)Math.Round(ThresholdSlider.Value);
        var rules = CurrentRules;

        SetBusy(true);
        ShowFindings([]);
        SetStatus(Strings.DuplicateCleanupScanningStatus, CleanupStatus.Busy);

        try
        {
            var result = await Task.Run(
                () => _cleanupService.Scan(folders, references, threshold, token, rules),
                token);

            ShowFindings(result.Findings);

            var failedText = result.FailedCount > 0
                ? Strings.Format(nameof(Strings.DuplicateCleanupScanFailedSuffixFormat), result.FailedCount, Plural(result.FailedCount))
                : string.Empty;

            SetStatus(
                CloudFileState.WithNote(
                    Strings.Format(nameof(Strings.DuplicateCleanupScanResultFormat), result.FileCount, Plural(result.FileCount), result.ExactGroupCount, Plural(result.ExactGroupCount), result.SimilarPairCount, Plural(result.SimilarPairCount), failedText),
                    result.LeftInCloudCount),
                _findings.Count > 0 ? CleanupStatus.Ready : CleanupStatus.Warning);
        }
        catch (OperationCanceledException)
        {
            SetStatus(Strings.DuplicateCleanupScanCanceled, CleanupStatus.Warning);
        }
        finally
        {
            if (ReferenceEquals(_scanCancellation, scanCancellation))
                _scanCancellation = null;
            SetBusy(false);
        }
    }

    private void CancelScanButton_Click(object sender, RoutedEventArgs e)
    {
        _scanCancellation?.Cancel();
        SetStatus(_recycling ? Strings.DuplicateCleanupCancelingRecycle : Strings.DuplicateCleanupCancelingScan, CleanupStatus.Busy);
    }

    private void RemoveScanFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (ScanFoldersList.SelectedItem is string folder)
            _scanFolders.Remove(folder);
    }

    private void ClearScanFoldersButton_Click(object sender, RoutedEventArgs e)
        => _scanFolders.Clear();

    private void RemoveReferenceFolderButton_Click(object sender, RoutedEventArgs e)
    {
        if (ReferenceFoldersList.SelectedItem is string folder)
            _referenceFolders.Remove(folder);
    }

    private void ClearReferenceFoldersButton_Click(object sender, RoutedEventArgs e)
        => _referenceFolders.Clear();

    private void ThresholdSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (ThresholdText is null)
            return;

        ThresholdText.Text = ((int)Math.Round(e.NewValue)).ToString(System.Globalization.CultureInfo.InvariantCulture);
        if (_findings.Count > 0)
            SetStatus(Strings.DuplicateCleanupThresholdChanged, CleanupStatus.Warning);
    }

    private void FindingsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingFindings)
            return;

        _isReviewing = false;
        RenderSelectedFinding();
    }

    private void RulesButton_Click(object sender, RoutedEventArgs e)
    {
        _isReviewing = !_isReviewing;
        RenderSelectedFinding();
    }

    private void MoveRuleUpButton_Click(object sender, RoutedEventArgs e) => MoveRule(sender, -1);

    private void MoveRuleDownButton_Click(object sender, RoutedEventArgs e) => MoveRule(sender, 1);

    private void MoveRule(object sender, int offset)
    {
        if (sender is FrameworkElement { DataContext: DuplicateKeepRuleRow row })
            MoveRule(_ruleRows.IndexOf(row), offset);
    }

    internal void MoveRule(int index, int offset)
    {
        if (index < 0 || index + offset < 0 || index + offset >= _ruleRows.Count)
            return;

        _ruleRows.Move(index, index + offset);
        OnRulesChanged();
    }

    private void ResetRulesButton_Click(object sender, RoutedEventArgs e)
    {
        LoadRuleRows(DuplicateKeepRules.Default);
        OnRulesChanged();
    }

    private void IncludeSimilarCheckBox_Click(object sender, RoutedEventArgs e)
        => UpdateReview();

    private async void QuarantinePlanButton_Click(object sender, RoutedEventArgs e)
        => await QuarantineAsync(_plan.Removals);

    private async void UndoCleanupButton_Click(object sender, RoutedEventArgs e)
        => await UndoCleanupAsync();

    private void MarkNotDuplicateButton_Click(object sender, RoutedEventArgs e)
    {
        var finding = SelectedFinding;
        if (finding is null)
            return;

        RemoveFinding(finding);
        SetStatus(Strings.DuplicateCleanupMarkedNotDuplicate, CleanupStatus.Ready);
    }

    private void CompareSelectedButton_Click(object sender, RoutedEventArgs e)
    {
        var finding = SelectedFinding;
        if (finding?.PrimaryCandidate is null || finding.SecondaryCandidate is null)
        {
            SetStatus(Strings.DuplicateCleanupSelectFindingBeforeComparing, CleanupStatus.Warning);
            return;
        }

        if (!File.Exists(finding.PrimaryCandidate.Path) || !File.Exists(finding.SecondaryCandidate.Path))
        {
            SetStatus(Strings.DuplicateCleanupCompareFileUnavailable, CleanupStatus.Warning);
            return;
        }

        CompareRequested?.Invoke(
            this,
            new DuplicateCompareRequestedEventArgs(
                finding.PrimaryCandidate.Path,
                finding.SecondaryCandidate.Path));
        SetStatus(Strings.DuplicateCleanupOpenedCompare, CleanupStatus.Ready);
    }

    private async void QuarantineExtrasButton_Click(object sender, RoutedEventArgs e)
        => await QuarantineAsync(SelectedRemovals());

    internal async Task QuarantineAsync(IReadOnlyList<DuplicateCleanupRemoval> removals)
    {
        if (removals.Count == 0)
        {
            SetStatus(Strings.DuplicateCleanupNoExtrasToQuarantine, CleanupStatus.Warning);
            return;
        }

        SetBusy(true);
        SetStatus(Strings.Format(nameof(Strings.DuplicateCleanupMovingToQuarantineFormat), removals.Count, Plural(removals.Count)), CleanupStatus.Busy);

        try
        {
            var (result, batchId) = await Task.Run(() =>
            {
                var moved = _cleanupService.Quarantine(removals);
                return (moved, DuplicateCleanupService.Record(moved, _recoveryCenter));
            });

            if (result.MovedCount > 0)
            {
                SetUndoBatch(batchId);
                DropRemovedFiles(result.Moved.Select(moved => moved.SourcePath));
            }

            if (!result.IsAvailable)
            {
                SetStatus(Strings.DuplicateCleanupQuarantineUnavailable, CleanupStatus.Error);
            }
            else if (result.FailedCount > 0)
            {
                SetStatus(
                    Strings.Format(nameof(Strings.DuplicateCleanupQuarantinePartialFormat), result.MovedCount, Plural(result.MovedCount), result.FailedCount) +
                    " " + Path.GetFileName(result.Failed[0].Path) + ": " + result.Failed[0].Error,
                    CleanupStatus.Warning);
            }
            else
            {
                SetStatus(Strings.Format(nameof(Strings.DuplicateCleanupQuarantineSuccessFormat), result.MovedCount, Plural(result.MovedCount), result.BatchDirectory), CleanupStatus.Ready);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
        {
            SetStatus(ex.Message, CleanupStatus.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void RecycleExtrasButton_Click(object sender, RoutedEventArgs e)
        => await RecycleExtrasAsync(SelectedRemovals());

    /// <summary>
    /// Sends the extras to the Recycle Bin a hundred at a time on a thread of its own, so the window
    /// keeps drawing and Cancel stops it between batches.
    /// </summary>
    internal async Task RecycleExtrasAsync(IReadOnlyList<DuplicateCleanupRemoval> removals)
    {
        if (removals.Count == 0)
        {
            SetStatus(Strings.DuplicateCleanupNoExtrasToRecycle, CleanupStatus.Warning);
            return;
        }

        // One group in the recovery log, so Undo cleanup brings back the files and their sidecars.
        var batchId = Guid.NewGuid().ToString("N");
        var recycledAt = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        _scanCancellation?.Cancel();
        _scanCancellation?.Dispose();
        _scanCancellation = new CancellationTokenSource();
        var token = _scanCancellation.Token;
        var progress = new UiProgress<int>(done => SetStatus(
            Strings.Format(nameof(Strings.RecycleProgressFormat), done, removals.Count), CleanupStatus.Busy));
        SetBusy(true);
        _recycling = true;
        SetStatus(Strings.Format(nameof(Strings.RecycleProgressFormat), 0, removals.Count), CleanupStatus.Busy);
        DuplicateCleanupRecycleResult result;
        try
        {
            result = await StaWork.Run(() => _cleanupService.Recycle(
                removals,
                paths =>
                {
                    var deleted = _deleteService.DeleteMany(paths, batchId);
                    for (var i = 0; i < paths.Count; i++)
                        recycledAt[paths[i]] = deleted[i].RecycledPath;
                    return deleted;
                },
                progress: progress,
                cancellationToken: token), "Recycle Bin");
        }
        finally
        {
            progress.Finish();
            _recycling = false;
            SetBusy(false);
        }

        DuplicateCleanupService.RecordInherited(result.Inherited, _recoveryCenter, batchId);
        foreach (var path in result.Recycled)
        {
            _recoveryCenter.RecordRecycleBin(
                path,
                Strings.DuplicateCleanupRecycleRecoveryReason,
                Strings.Format(nameof(Strings.DuplicateCleanupRecycleRecoveryDetailFormat), Path.GetFileName(path)),
                recycledAt.GetValueOrDefault(path),
                batchId);
        }

        if (result.RemovedPaths.Count > 0)
        {
            SetUndoBatch(batchId);
            DropRemovedFiles(result.RemovedPaths);
        }

        if (result.IsCanceled)
        {
            SetStatus(Strings.Format(nameof(Strings.DuplicateCleanupRecycleCanceledFormat), result.RemovedPaths.Count, Plural(result.RemovedPaths.Count)), CleanupStatus.Warning);
            return;
        }

        var deleted = result.Recycled.Count;
        var failed = result.FailedCount;
        var status = failed > 0
            ? Strings.Format(nameof(Strings.DuplicateCleanupRecyclePartialFormat), deleted, Plural(deleted), failed)
            : Strings.Format(nameof(Strings.DuplicateCleanupRecycleSuccessFormat), deleted, Plural(deleted));
        SetStatus(
            RecycleBinDeleteService.DescribeResult(status, deleted, result.QuarantinedCount, failed),
            failed > 0 ? CleanupStatus.Warning : CleanupStatus.Ready);
    }

    internal async Task UndoCleanupAsync()
    {
        if (_undoBatchId is not { } batchId)
            return;

        SetBusy(true);
        SetStatus(Strings.DuplicateCleanupUndoing, CleanupStatus.Busy);
        try
        {
            var result = await Task.Run(() => _recoveryCenter.RestoreBatch(batchId));
            SetUndoBatch(null);
            SetStatus(result.Message, result.FailedCount == 0 ? CleanupStatus.Ready : CleanupStatus.Warning);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void SetUndoBatch(string? batchId)
    {
        _undoBatchId = batchId;
        UndoCleanupButton.Visibility = batchId is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private IReadOnlyList<DuplicateKeepRule> CurrentRules => _ruleRows.Select(row => row.ToRule()).ToArray();

    private void LoadRuleRows(IReadOnlyList<DuplicateKeepRule> rules)
    {
        _ruleRows.Clear();
        foreach (var rule in rules)
        {
            var row = new DuplicateKeepRuleRow(rule);
            row.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName is nameof(DuplicateKeepRuleRow.IsEnabled) or nameof(DuplicateKeepRuleRow.Choice))
                    OnRulesChanged();
            };
            _ruleRows.Add(row);
        }

        UpdateRuleMoves();
    }

    private void UpdateRuleMoves()
    {
        for (var i = 0; i < _ruleRows.Count; i++)
        {
            _ruleRows[i].CanMoveUp = i > 0;
            _ruleRows[i].CanMoveDown = i < _ruleRows.Count - 1;
        }
    }

    private void OnRulesChanged()
    {
        UpdateRuleMoves();
        DuplicateKeepRules.Save(_settings, CurrentRules);
        ReplaceFindings(DuplicateCleanupService.ApplyKeepRules(_findings, CurrentRules));
    }

    internal void ShowFindings(IReadOnlyList<DuplicateCleanupFinding> findings)
    {
        FindingsList.SelectedIndex = -1;
        ReplaceFindings(findings);
    }

    /// <summary>Takes files that are gone out of every group. A group with one file left isn't a duplicate anymore.</summary>
    private void DropRemovedFiles(IEnumerable<string> paths)
    {
        var removed = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        ReplaceFindings(_findings
            .Select(finding => finding.Candidates.Any(candidate => removed.Contains(candidate.Path))
                ? finding with { Candidates = finding.Candidates.Where(candidate => !removed.Contains(candidate.Path)).ToArray() }
                : finding)
            .Where(finding => finding.CandidateCount > 1)
            .ToArray());
    }

    private void ReplaceFindings(IReadOnlyList<DuplicateCleanupFinding> findings)
    {
        var index = FindingsList.SelectedIndex;
        _isUpdatingFindings = true;
        try
        {
            _findings.Clear();
            foreach (var finding in findings)
                _findings.Add(finding);
            FindingsList.SelectedIndex = Math.Min(Math.Max(index, 0), _findings.Count - 1);
        }
        finally
        {
            _isUpdatingFindings = false;
        }

        UpdateFindingCount();
        RenderSelectedFinding();
    }

    /// <summary>Counts what a cleanup of every group would remove. Nothing moves until the button is pressed.</summary>
    private void UpdateReview()
    {
        _plan = DuplicateCleanupService.BuildPlan(_findings, CurrentRules, IncludeSimilarCheckBox.IsChecked == true);
        var lines = _ruleRows
            .Where(row => row.IsEnabled)
            .Select(row => (DuplicateKeepRuleKind?)row.ToRule().Kind)
            .Append(null)
            .Select(rule => (Name: DuplicateKeepRuleRow.DisplayName(rule), Count: _plan.CountDecidedBy(rule)))
            .Select(line => Strings.Format(nameof(Strings.DuplicateCleanupReviewLineFormat), line.Name, line.Count, Plural(line.Count)))
            .ToList();
        var held = _plan.HeldBack.Count;
        if (held > 0)
            lines.Add(Strings.Format(nameof(Strings.DuplicateCleanupReviewHeldFormat), held, Plural(held)));

        var count = _plan.Removals.Count;
        var isEmpty = count == 0 && held == 0;
        ReviewList.ItemsSource = lines;
        ReviewList.Visibility = isEmpty ? Visibility.Collapsed : Visibility.Visible;
        ReviewEmptyText.Visibility = isEmpty ? Visibility.Visible : Visibility.Collapsed;
        ReviewHeldText.Visibility = held > 0 ? Visibility.Visible : Visibility.Collapsed;
        QuarantinePlanText.Text = Strings.Format(nameof(Strings.DuplicateCleanupReviewQuarantineFormat), count, Plural(count));
        System.Windows.Automation.AutomationProperties.SetName(QuarantinePlanButton, QuarantinePlanText.Text);
        QuarantinePlanButton.IsEnabled = count > 0;
    }

    private DuplicateCleanupFinding? SelectedFinding => FindingsList.SelectedItem as DuplicateCleanupFinding;

    private void RenderSelectedFinding()
    {
        var finding = SelectedFinding;
        if (finding?.PrimaryCandidate is null || finding.SecondaryCandidate is null)
        {
            ResetDetail();
            return;
        }

        ShowWorkspace(DetailPanel);
        DetailTitle.Text = finding.Title;
        DetailSummary.Text = finding.Summary;
        DetailHelpText.Text = finding.ExtraCandidates.Count == 1
            ? Strings.DuplicateCleanupHelpTextSingleExtra
            : Strings.Format(nameof(Strings.DuplicateCleanupHelpTextMultipleExtrasFormat), finding.ExtraCandidates.Count);

        var rules = CurrentRules;
        ExtrasList.ItemsSource = finding.ExtraCandidates
            .Select(extra => new DuplicateExtraRow(finding.PrimaryCandidate, extra, rules))
            .ToArray();

        RenderCandidate(finding.PrimaryCandidate, PrimaryPreview, PrimaryNameText, PrimaryFolderText, PrimarySizeText, PrimaryReferenceBadge, Strings.DuplicateCleanupKeepCandidate);
        RenderCandidate(finding.SecondaryCandidate, SecondaryPreview, SecondaryNameText, SecondaryFolderText, SecondarySizeText, SecondaryReferenceBadge, Strings.DuplicateCleanupExtraCandidate);
    }

    private static void RenderCandidate(
        DuplicateCleanupCandidate candidate,
        Image preview,
        TextBlock nameText,
        TextBlock folderText,
        TextBlock sizeText,
        Border badge,
        string role)
    {
        nameText.Text = candidate.FileName;
        nameText.ToolTip = candidate.Path;
        folderText.Text = candidate.Folder;
        folderText.ToolTip = candidate.Folder;
        sizeText.Text = $"{candidate.SizeText} - {candidate.ReferenceText} - SHA {candidate.ShortHash}";
        badge.Visibility = candidate.IsReference || role == Strings.DuplicateCleanupKeepCandidate
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (badge.Child is TextBlock badgeText)
            badgeText.Text = candidate.IsReference ? Strings.DuplicateCleanupReferenceCandidate : role;

        preview.Source = null;
        preview.ToolTip = candidate.Path;
        preview.Tag = candidate.Path;
        _ = LoadCandidatePreviewAsync(candidate.Path, preview, Strings.DuplicateCleanupPreviewUnavailable);
    }

    private static async Task LoadCandidatePreviewAsync(string path, Image preview, string unavailableText)
    {
        try
        {
            var source = await Task.Run(() => ImageLoader.LoadListPreview(path));
            if (!string.Equals(preview.Tag as string, path, StringComparison.OrdinalIgnoreCase))
                return;

            preview.Source = source;
            preview.ToolTip = path;
        }
        catch
        {
            if (!string.Equals(preview.Tag as string, path, StringComparison.OrdinalIgnoreCase))
                return;

            preview.Source = null;
            preview.ToolTip = unavailableText;
        }
    }

    private void ResetDetail()
    {
        ShowWorkspace(EmptyState);
        ExtrasList.ItemsSource = null;
        PrimaryPreview.Source = null;
        SecondaryPreview.Source = null;
        PrimaryPreview.Tag = null;
        SecondaryPreview.Tag = null;
    }

    private void ShowWorkspace(UIElement panel)
    {
        var shown = _isReviewing ? RulesPanel : panel;
        foreach (var candidate in new UIElement[] { EmptyState, DetailPanel, RulesPanel })
            candidate.Visibility = ReferenceEquals(candidate, shown) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RemoveFinding(DuplicateCleanupFinding finding)
        => ReplaceFindings(_findings.Where(other => !ReferenceEquals(other, finding)).ToArray());

    internal IReadOnlyList<DuplicateCleanupRemoval> SelectedRemovals()
        => ExtrasList.Items.OfType<DuplicateExtraRow>()
            .Where(row => row.IsSelected)
            .Select(row => row.ToRemoval())
            .ToArray();

    private void SetBusy(bool busy)
    {
        AddFolderButton.IsEnabled = !busy;
        AddReferenceFolderButton.IsEnabled = !busy;
        ScanButton.IsEnabled = !busy;
        CancelScanButton.IsEnabled = busy;
        FindingsList.IsEnabled = !busy;
        DetailPanel.IsEnabled = !busy;
        RulesPanel.IsEnabled = !busy;
        UndoCleanupButton.IsEnabled = !busy;
    }

    private void UpdateFindingCount()
    {
        FindingCountText.Text = _findings.Count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        UpdateReview();
    }

    private void SetStatus(string message, CleanupStatus status)
    {
        StatusText.Text = message;
        StatusDot.ShowStatus(status switch
        {
            CleanupStatus.Busy => "AccentBrush",
            CleanupStatus.Warning => "YellowBrush",
            CleanupStatus.Error => "RedBrush",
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

    private static bool TryNormalizeFolder(string folder, out string normalized)
    {
        normalized = string.Empty;
        if (string.IsNullOrWhiteSpace(folder))
            return false;

        try
        {
            var full = Path.GetFullPath(folder);
            if (!Directory.Exists(full))
                return false;

            normalized = full;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return false;
        }
    }

    private static string Plural(int count) => count == 1 ? string.Empty : "s";

    private enum CleanupStatus
    {
        Ready,
        Busy,
        Warning,
        Error
    }
}
