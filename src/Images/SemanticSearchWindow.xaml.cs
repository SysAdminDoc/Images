using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Images.Localization;
using Images.Services;
using Microsoft.Data.Sqlite;
using Microsoft.ML.OnnxRuntime;
using Microsoft.Win32;

namespace Images;

public sealed record SemanticSearchOpenRequestedEventArgs(string Path);

public sealed record SemanticSearchResultRow(
    string SourcePath,
    string FileName,
    string Folder,
    string ScoreText,
    string MatchedText)
{
    public override string ToString() => $"{FileName}, {ScoreText}";
}

public sealed record SemanticSearchRootRow(string RootPath, bool IsOnline, string StateText)
{
    public override string ToString() => $"{RootPath}, {StateText}";
}

public sealed record SemanticModelOption(string Id, string Label)
{
    public override string ToString() => Label;
}

public partial class SemanticSearchWindow : Window
{
    private SemanticSearchService _semanticSearch;
    private bool _ownsSemanticSearch;
    private readonly Func<SemanticSearchService> _createService;
    private readonly SettingsService _settings;
    private bool _fillingModels;
    private readonly Action<string> _revealPathInExplorer;
    private readonly ObservableCollection<SemanticSearchRootRow> _roots = [];
    private readonly ObservableCollection<SemanticSearchResultRow> _results = [];
    private string? _emptySearchQuery;
    private CancellationTokenSource? _indexCancellation;
    private Task<SemanticSearchIndexResult>? _indexTask;
    private bool _isClosed;

    public event EventHandler<SemanticSearchOpenRequestedEventArgs>? OpenRequested;

    public SemanticSearchWindow()
        : this(null)
    {
    }

    internal SemanticSearchWindow(
        SemanticSearchService? semanticSearch,
        Action<string>? revealPathInExplorer = null,
        Func<SemanticSearchService>? createService = null,
        SettingsService? settings = null)
    {
        _settings = settings ?? SettingsService.Instance;
        _createService = createService ?? (() => new SemanticSearchService(null, settings: _settings));
        _semanticSearch = semanticSearch ?? _createService();
        _ownsSemanticSearch = semanticSearch is null;
        _revealPathInExplorer = revealPathInExplorer ?? ShellIntegration.RevealPathInExplorer;
        InitializeComponent();
        FillModels();

        RootsList.ItemsSource = _roots;
        ResultsList.ItemsSource = _results;
        BuildSketchPad();
        LoadRegisteredRoots();
        RefreshStatus();
        var offlineCount = _roots.Count(root => !root.IsOnline);
        if (offlineCount > 0)
            SetStatus(Strings.Format(nameof(Strings.SemanticSearchOfflineRootsFormat), offlineCount), SearchStatus.Warning);
        ShowLibraryInUse();
        UpdateResultState();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            WindowChrome.ApplyDarkCaption(hwnd);
        };
        Loaded += (_, _) => RebuildIfModelChanged();
        Closed += (_, _) => CancelAndDisposeAfterIndexing();
    }

    private void FillModels()
    {
        _fillingModels = true;
        ModelBox.ItemsSource = new[]
        {
            new SemanticModelOption(SemanticSearchService.ClipModelChoice, Strings.SemanticSearchModelClip),
            new SemanticModelOption(SemanticSearchService.SigLipModelChoice, Strings.SemanticSearchModelSigLip)
        };
        var chosen = SemanticSearchService.GetChosenModel(_settings);
        ModelBox.SelectedItem = ((SemanticModelOption[])ModelBox.ItemsSource).First(option => option.Id == chosen);
        _fillingModels = false;
    }

    private async void ModelBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_fillingModels || ModelBox.SelectedItem is not SemanticModelOption option ||
            option.Id == SemanticSearchService.GetChosenModel(_settings))
            return;

        _settings.SetString(Keys.SemanticSearchModel, option.Id);
        await SwitchModelAsync(option);
    }

    /// <summary>Loads the chosen model in a new service, then rebuilds the index when it holds another model's rows.</summary>
    internal async Task SwitchModelAsync(SemanticModelOption option)
    {
        SetBusy(true);
        SetStatus(Strings.Format(nameof(Strings.SemanticSearchLoadingModelFormat), option.Label), SearchStatus.Busy);
        SemanticSearchService next;
        try
        {
            next = await Task.Run(_createService);
        }
        catch (Exception ex) when (IsSemanticOperationFailure(ex))
        {
            if (!_isClosed)
            {
                SetStatus(Strings.Format(nameof(Strings.SemanticSearchOperationFailedFormat), ex.Message), SearchStatus.Error);
                SetBusy(false);
            }
            return;
        }

        if (_isClosed)
        {
            next.Dispose();
            return;
        }

        var previous = _semanticSearch;
        var ownedPrevious = _ownsSemanticSearch;
        _semanticSearch = next;
        _ownsSemanticSearch = true;
        if (ownedPrevious)
            previous.Dispose();

        _emptySearchQuery = null;
        _results.Clear();
        UpdateResultState();
        SetBusy(false);
        RefreshStatus();
        SetStatus(next.Provider.StatusText, string.IsNullOrWhiteSpace(next.FallbackReason) ? SearchStatus.Ready : SearchStatus.Warning);
        if (RebuildIfModelChanged() is { } rebuild)
            await rebuild;
    }

    // A real model that finds another model's rows rebuilds the index with itself. A fallback
    // model doesn't, so a missing file never throws away a good index.
    internal Task? RebuildIfModelChanged()
    {
        var status = _semanticSearch.GetStatus();
        if (_indexTask is not null || _roots.Count == 0 || status.OtherModelCount == 0 ||
            !string.IsNullOrWhiteSpace(status.ProviderFallbackReason))
            return null;

        var label = (ModelBox.SelectedItem as SemanticModelOption)?.Label ?? status.ModelId;
        return StartIndexingAsync(Strings.Format(nameof(Strings.SemanticSearchRebuildingForModelFormat), label));
    }

    public void AddSearchRoot(string folder)
    {
        if (TryNormalizeFolder(folder, out var normalized) &&
            !_roots.Any(root => string.Equals(root.RootPath, normalized, StringComparison.OrdinalIgnoreCase)) &&
            _semanticSearch.Catalog.RegisterRoot(normalized))
        {
            var row = CreateRootRow(normalized, isOnline: true);
            _roots.Add(row);
            RootsList.SelectedItem = row;
            SetStatus(Strings.Format(nameof(Strings.SemanticSearchAddedRootFormat), normalized), SearchStatus.Ready);
        }
    }

    private SemanticSearchResultRow? SelectedResult => ResultsList.SelectedItem as SemanticSearchResultRow;

    private void AddFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var folder = PickFolder(Strings.SemanticSearchAddFolderDialogTitle);
        if (folder is not null)
            AddSearchRoot(folder);
    }

    /// <summary>Says so in the status bar while another program holds the library. True when it does.</summary>
    internal bool ShowLibraryInUse()
    {
        var catalog = _semanticSearch.Catalog;
        if (!catalog.IsInUse || catalog.Reopen())
            return false;

        SetStatus(Strings.SemanticSearchLibraryInUse, SearchStatus.Error);
        return true;
    }

    private async void IndexButton_Click(object sender, RoutedEventArgs e)
    {
        if (ShowLibraryInUse())
            return;

        if (_roots.Count == 0)
        {
            SetStatus(Strings.SemanticSearchAddFolderBeforeIndexing, SearchStatus.Warning);
            return;
        }

        await StartIndexingAsync(Strings.SemanticSearchBuildingIndex);
    }

    private async Task StartIndexingAsync(string busyMessage)
    {
        _indexCancellation?.Cancel();
        _indexCancellation?.Dispose();
        _indexCancellation = new CancellationTokenSource();
        var indexCancellation = _indexCancellation;
        var token = indexCancellation.Token;
        var roots = _roots.Select(root => root.RootPath).ToArray();

        SetBusy(true);
        SetStatus(busyMessage, SearchStatus.Busy);

        Task<SemanticSearchIndexResult>? indexTask = null;
        try
        {
            indexTask = Task.Run(() => _semanticSearch.Rebuild(roots, token), token);
            _indexTask = indexTask;
            var result = await indexTask;
            if (_isClosed)
                return;

            RefreshStatus();
            SetStatus(
                CloudFileState.WithNote(
                    Strings.Format(nameof(Strings.SemanticSearchIndexedResultFormat), result.IndexedCount, result.CatalogedCount, Plural(result.CatalogedCount), result.FailedCount, Plural(result.FailedCount)),
                    result.LeftInCloudCount),
                result.IndexedCount > 0 ? SearchStatus.Ready : SearchStatus.Warning);
        }
        catch (OperationCanceledException)
        {
            if (!_isClosed)
            {
                SetStatus(Strings.SemanticSearchIndexingCanceled, SearchStatus.Warning);
                RefreshStatus();
            }
        }
        catch (Exception ex) when (IsSemanticOperationFailure(ex))
        {
            if (!_isClosed)
            {
                SetStatus(Strings.Format(nameof(Strings.SemanticSearchOperationFailedFormat), ex.Message), SearchStatus.Error);
                RefreshStatus();
            }
        }
        finally
        {
            if (ReferenceEquals(_indexTask, indexTask))
                _indexTask = null;
            if (ReferenceEquals(_indexCancellation, indexCancellation))
            {
                _indexCancellation = null;
                if (!_isClosed)
                    indexCancellation.Dispose();
            }

            if (!_isClosed)
                SetBusy(false);
        }
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        _indexCancellation?.Cancel();
        SetStatus(Strings.SemanticSearchCancelingIndexing, SearchStatus.Busy);
    }

    private void RemoveRootButton_Click(object sender, RoutedEventArgs e)
    {
        if (RootsList.SelectedItem is SemanticSearchRootRow root && _semanticSearch.Catalog.RemoveRoot(root.RootPath))
            _roots.Remove(root);
    }

    private void RootsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => LocateRootButton.IsEnabled = RootsList.IsEnabled && RootsList.SelectedItem is SemanticSearchRootRow { IsOnline: false };

    private async void LocateRootButton_Click(object sender, RoutedEventArgs e)
    {
        if (RootsList.SelectedItem is not SemanticSearchRootRow root)
            return;

        var dialog = new OpenFolderDialog { Title = Strings.SemanticSearchLocateFolderTitle };
        if (dialog.ShowDialog(this) != true)
            return;

        SetBusy(true);
        CancelButton.IsEnabled = false;
        SetStatus(Strings.SemanticSearchLocatingFolder, SearchStatus.Busy);
        var result = await Task.Run(() => _semanticSearch.RelinkRoot(root.RootPath, dialog.FolderName));
        if (_isClosed)
            return;

        SetBusy(false);
        LoadRegisteredRoots();
        SetStatus(
            result.Outcome switch
            {
                CatalogRelinkOutcome.Relinked => Strings.Format(nameof(Strings.SemanticSearchRelinkedFormat), result.MovedCount, result.ToRoot),
                CatalogRelinkOutcome.Mismatch => Strings.Format(nameof(Strings.SemanticSearchRelinkMismatchFormat), Path.GetFileName(result.MismatchPath)),
                CatalogRelinkOutcome.Overlaps => Strings.SemanticSearchRelinkOverlaps,
                _ => Strings.SemanticSearchRelinkFailed,
            },
            result.Succeeded ? SearchStatus.Ready : SearchStatus.Warning);
    }

    private void ClearRootsButton_Click(object sender, RoutedEventArgs e)
    {
        foreach (var root in _roots.ToArray())
            _semanticSearch.Catalog.RemoveRoot(root.RootPath);
        LoadRegisteredRoots();
    }

    private void ClearIndexButton_Click(object sender, RoutedEventArgs e)
    {
        if (!_semanticSearch.Clear())
        {
            RefreshStatus();
            SetStatus(Strings.Format(nameof(Strings.SemanticSearchOperationFailedFormat), Strings.SemanticSearchStorageUnavailable), SearchStatus.Error);
            return;
        }

        _emptySearchQuery = null;
        _results.Clear();
        RefreshStatus();
        UpdateResultState();
        SetStatus(Strings.SemanticSearchIndexDeleted, SearchStatus.Ready);
    }

    private void UseSelectedRootButton_Click(object sender, RoutedEventArgs e)
    {
        if (RootsList.SelectedItem is SemanticSearchRootRow root)
        {
            FolderFilterTextBox.Text = root.RootPath;
            SetStatus(Strings.SemanticSearchFilterSet, SearchStatus.Ready);
        }
    }

    private void LoadRegisteredRoots()
    {
        _roots.Clear();
        foreach (var root in _semanticSearch.Catalog.GetRoots())
            _roots.Add(CreateRootRow(root.RootPath, root.IsOnline));
    }

    private static SemanticSearchRootRow CreateRootRow(string rootPath, bool isOnline)
        => new(
            rootPath,
            isOnline,
            isOnline ? Strings.SemanticSearchRootOnline : Strings.SemanticSearchRootOffline);

    private void SearchButton_Click(object sender, RoutedEventArgs e)
        => RunSearch();

    private void QueryTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            RunSearch();
            e.Handled = true;
        }
    }

    private void OpenResultButton_Click(object sender, RoutedEventArgs e)
    {
        var result = SelectedResult;
        if (result is null)
        {
            SetStatus(Strings.SemanticSearchSelectBeforeOpening, SearchStatus.Warning);
            return;
        }

        if (!File.Exists(result.SourcePath))
        {
            SetStatus(Strings.SemanticSearchResultNoLongerExists, SearchStatus.Warning);
            return;
        }

        OpenRequested?.Invoke(this, new SemanticSearchOpenRequestedEventArgs(result.SourcePath));
        SetStatus(Strings.Format(nameof(Strings.SemanticSearchOpenedFormat), result.FileName), SearchStatus.Ready);
    }

    private void RevealResultButton_Click(object sender, RoutedEventArgs e)
    {
        RevealResult(SelectedResult);
    }

    internal void RevealResult(SemanticSearchResultRow? result)
    {
        if (result is null)
        {
            SetStatus(Strings.SemanticSearchSelectBeforeRevealing, SearchStatus.Warning);
            return;
        }

        if (!File.Exists(result.SourcePath))
        {
            SetStatus(Strings.SemanticSearchResultNoLongerExists, SearchStatus.Warning);
            return;
        }

        try
        {
            _revealPathInExplorer(result.SourcePath);
            SetStatus(Strings.Format(nameof(Strings.SemanticSearchRevealedFormat), result.FileName), SearchStatus.Ready);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            SetStatus(Strings.Format(nameof(Strings.SemanticSearchCouldNotRevealFormat), ex.Message), SearchStatus.Error);
        }
    }

    private void ResultsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        OpenResultButton.IsEnabled = SelectedResult is not null;
        RevealResultButton.IsEnabled = SelectedResult is not null;
        MoreLikeThisButton.IsEnabled = SelectedResult is not null;
    }

    private void FindTextButton_Click(object sender, RoutedEventArgs e) => RunTextSearch();

    internal void RunTextSearch()
    {
        var phrase = QueryTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(phrase))
        {
            SetStatus(Strings.SemanticSearchEnterQuery, SearchStatus.Warning);
            return;
        }

        var filter = FolderFilterTextBox.Text.Trim();
        _emptySearchQuery = phrase;
        _results.Clear();
        foreach (var match in _semanticSearch.Catalog.SearchText(phrase))
        {
            var folder = Path.GetDirectoryName(match.SourcePath) ?? "";
            if (filter.Length > 0 && !folder.Contains(filter, StringComparison.OrdinalIgnoreCase))
                continue;
            _results.Add(new SemanticSearchResultRow(match.SourcePath, Path.GetFileName(match.SourcePath), folder, "", match.Snippet));
        }

        UpdateResultState();
        if (_results.Count > 0)
            ResultsList.SelectedIndex = 0;
        SetStatus(
            _results.Count == 0
                ? Strings.SemanticSearchTextNoMatches
                : Strings.Format(nameof(Strings.SemanticSearchTextFoundFormat), _results.Count, Plural(_results.Count)),
            _results.Count == 0 ? SearchStatus.Warning : SearchStatus.Ready);
    }

    private async void MoreLikeThisButton_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedResult is { } result)
            await FindSimilarToAsync(result.SourcePath);
    }

    /// <summary>Lists the indexed photos that look like <paramref name="path"/>.</summary>
    internal async Task FindSimilarToAsync(string path)
    {
        var fileName = Path.GetFileName(path);
        var folderFilter = FolderFilterTextBox.Text;
        SetStatus(Strings.Format(nameof(Strings.SemanticSearchSimilarSearchingFormat), fileName), SearchStatus.Busy);
        SetBusy(true);
        IReadOnlyList<SemanticSearchResult>? matches;
        try
        {
            // An unindexed photo runs the image model once, which shouldn't hold up the window.
            matches = await Task.Run(() => _semanticSearch.SearchSimilar(path, folderFilter: folderFilter));
        }
        catch (Exception ex) when (IsSemanticOperationFailure(ex))
        {
            _emptySearchQuery = null;
            _results.Clear();
            UpdateResultState();
            SetStatus(Strings.Format(nameof(Strings.SemanticSearchOperationFailedFormat), ex.Message), SearchStatus.Error);
            return;
        }
        finally
        {
            if (!_isClosed)
                SetBusy(false);
        }

        if (_isClosed)
            return;

        RefreshStatus();
        if (matches is null)
        {
            _emptySearchQuery = null;
            _results.Clear();
            UpdateResultState();
            SetStatus(Strings.SemanticSearchSimilarUnreadable, SearchStatus.Warning);
            return;
        }

        ShowResults(matches);
        if (_results.Count > 0)
            SetStatus(Strings.Format(nameof(Strings.SemanticSearchSimilarFoundFormat), _results.Count, Plural(_results.Count), fileName), SearchStatus.Ready);
    }

    private void RunSearch()
    {
        var query = QueryTextBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(query))
        {
            SetStatus(Strings.SemanticSearchEnterQuery, SearchStatus.Warning);
            return;
        }

        IReadOnlyList<SemanticSearchResult> matches;
        try
        {
            matches = _semanticSearch.Search(query, folderFilter: FolderFilterTextBox.Text);
        }
        catch (Exception ex) when (IsSemanticOperationFailure(ex))
        {
            _emptySearchQuery = null;
            _results.Clear();
            UpdateResultState();
            SetStatus(Strings.Format(nameof(Strings.SemanticSearchOperationFailedFormat), ex.Message), SearchStatus.Error);
            return;
        }

        ShowResults(matches, query);
    }

    // The query is what the empty card quotes when nothing matched; similar and sketch searches have none.
    private void ShowResults(IReadOnlyList<SemanticSearchResult> matches, string? query = null)
    {
        _emptySearchQuery = query;
        _results.Clear();
        foreach (var match in matches)
        {
            _results.Add(new SemanticSearchResultRow(
                match.SourcePath,
                match.FileName,
                match.Folder,
                match.Score.ToString("P1", CultureInfo.CurrentCulture),
                match.MatchedText));
        }

        UpdateResultState();
        if (_results.Count > 0)
            ResultsList.SelectedIndex = 0;

        SetStatus(
            _results.Count == 0
                ? Strings.SemanticSearchNoMatches
                : Strings.Format(nameof(Strings.SemanticSearchFoundResultsFormat), _results.Count, Plural(_results.Count)),
            _results.Count == 0 ? SearchStatus.Warning : SearchStatus.Ready);
    }

    // V40-23: the sketch pad. Each square holds the color painted there, or null for "anything".
    internal SketchColor?[] Sketch { get; } = new SketchColor?[SketchSearchService.CellCount];
    private readonly Button[] _sketchCells = new Button[SketchSearchService.CellCount];
    private readonly List<Button> _sketchSwatches = [];
    private SketchColor? _sketchBrush;

    private static IReadOnlyList<(string Name, SketchColor? Color)> SketchPalette() =>
    [
        (Strings.PhotoLabelRed, new SketchColor(214, 48, 49)),
        (Strings.SketchColorOrange, new SketchColor(238, 130, 34)),
        (Strings.PhotoLabelYellow, new SketchColor(246, 214, 60)),
        (Strings.PhotoLabelGreen, new SketchColor(64, 150, 64)),
        (Strings.SketchColorSky, new SketchColor(135, 190, 235)),
        (Strings.PhotoLabelBlue, new SketchColor(36, 92, 196)),
        (Strings.PhotoLabelPurple, new SketchColor(128, 72, 168)),
        (Strings.SketchColorBrown, new SketchColor(122, 82, 48)),
        (Strings.SketchColorWhite, new SketchColor(245, 245, 245)),
        (Strings.SketchColorGray, new SketchColor(128, 128, 128)),
        (Strings.SketchColorBlack, new SketchColor(20, 20, 20)),
        (Strings.SketchEraser, null),
    ];

    private void BuildSketchPad()
    {
        var squareStyle = (Style)FindResource("SketchSquare");
        foreach (var (name, color) in SketchPalette())
        {
            var swatch = new Button { Style = squareStyle, Width = 24, Height = 24, Margin = new Thickness(0, 0, 4, 4), Tag = color, ToolTip = name };
            AutomationProperties.SetName(swatch, name);
            if (color is { } paint)
                swatch.Background = ToBrush(paint);
            else
            {
                // A reference, not a copy, so a live theme switch recolours it (V140-278).
                var eraser = new TextBlock { Text = ((char)0xE75C).ToString(), FontFamily = (FontFamily)FindResource("IconFontFamily") };
                eraser.SetResourceReference(TextBlock.ForegroundProperty, "SubtextBrush");
                swatch.Content = eraser;
            }
            swatch.Click += (_, _) => SelectSketchBrush(swatch);
            SketchSwatches.Children.Add(swatch);
            _sketchSwatches.Add(swatch);
        }

        for (var i = 0; i < SketchSearchService.CellCount; i++)
        {
            var index = i;
            var cell = new Button { Style = squareStyle };
            AutomationProperties.SetName(cell, Strings.Format(nameof(Strings.SketchSearchCellFormat),
                (index / SketchSearchService.GridSize) + 1, (index % SketchSearchService.GridSize) + 1));
            cell.Click += (_, _) => PaintSketchCell(index);
            SketchGrid.Children.Add(cell);
            _sketchCells[index] = cell;
        }

        SelectSketchBrush(_sketchSwatches[0]);
    }

    private void SelectSketchBrush(Button swatch)
    {
        _sketchBrush = swatch.Tag as SketchColor?;
        foreach (var other in _sketchSwatches)
        {
            var selected = ReferenceEquals(other, swatch);
            other.SetResourceReference(BorderBrushProperty, selected ? "FocusRingBrush" : "HairlineBrush");
            other.BorderThickness = new Thickness(selected ? 2 : 1);
        }
    }

    internal void PaintSketchCell(int index)
    {
        Sketch[index] = _sketchBrush;
        _sketchCells[index].Background = _sketchBrush is { } paint ? ToBrush(paint) : Brushes.Transparent;
    }

    // Painting by dragging: the pressed square holds the mouse, so read the spot off the grid.
    private void SketchGrid_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || SketchGrid.ActualWidth <= 0 || SketchGrid.ActualHeight <= 0)
            return;

        var point = e.GetPosition(SketchGrid);
        var column = (int)(point.X / (SketchGrid.ActualWidth / SketchSearchService.GridSize));
        var row = (int)(point.Y / (SketchGrid.ActualHeight / SketchSearchService.GridSize));
        if (row is >= 0 and < SketchSearchService.GridSize && column is >= 0 and < SketchSearchService.GridSize)
            PaintSketchCell((row * SketchSearchService.GridSize) + column);
    }

    private void SketchClearButton_Click(object sender, RoutedEventArgs e)
    {
        for (var i = 0; i < SketchSearchService.CellCount; i++)
        {
            Sketch[i] = null;
            _sketchCells[i].Background = Brushes.Transparent;
        }
    }

    private void SketchFindButton_Click(object sender, RoutedEventArgs e)
        => RunSketchSearch();

    internal void RunSketchSearch()
    {
        if (Sketch.All(square => square is null))
        {
            SetStatus(Strings.SketchSearchPaintFirst, SearchStatus.Warning);
            return;
        }

        IReadOnlyList<SemanticSearchResult> matches;
        try
        {
            matches = _semanticSearch.SearchBySketch(Sketch, FolderFilterTextBox.Text);
        }
        catch (Exception ex) when (IsSemanticOperationFailure(ex))
        {
            _emptySearchQuery = null;
            _results.Clear();
            UpdateResultState();
            SetStatus(Strings.Format(nameof(Strings.SemanticSearchOperationFailedFormat), ex.Message), SearchStatus.Error);
            return;
        }

        ShowResults(matches);
    }

    internal IReadOnlyList<SemanticSearchResultRow> Results => _results;

    private static SolidColorBrush ToBrush(SketchColor color)
    {
        var brush = new SolidColorBrush(Color.FromRgb(color.R, color.G, color.B));
        brush.Freeze();
        return brush;
    }

    private void RefreshStatus()
    {
        var status = _semanticSearch.GetStatus();
        var providerStatus = string.IsNullOrWhiteSpace(status.ProviderFallbackReason)
            ? status.ProviderStatus
            : $"{status.ProviderStatus} {status.ProviderFallbackReason}";
        ProviderStatusText.Text = Strings.Format(nameof(Strings.SemanticSearchProviderStatusFormat), providerStatus, status.ModelId, status.ProviderId, status.Dimensions);
        IndexStatusText.Text = status.IsAvailable
            ? Strings.Format(nameof(Strings.SemanticSearchIndexStatusFormat), status.IndexedCount, Plural(status.IndexedCount), status.IndexPath, status.LastIndexedUtc is null ? Strings.SemanticSearchIndexStatusNever : status.LastIndexedUtc.Value.ToLocalTime().ToString("g", CultureInfo.CurrentCulture))
            : Strings.SemanticSearchStorageUnavailable;
    }

    private void SetBusy(bool busy)
    {
        AddFolderButton.IsEnabled = !busy;
        ModelBox.IsEnabled = !busy;
        IndexButton.IsEnabled = !busy;
        CancelButton.IsEnabled = busy;
        RootsList.IsEnabled = !busy;
        LocateRootButton.IsEnabled = !busy && RootsList.SelectedItem is SemanticSearchRootRow { IsOnline: false };
        SearchButton.IsEnabled = !busy;
        ClearIndexButton.IsEnabled = !busy;
    }

    // V140-286: the empty card says why it is empty. With no index it asks for one; with an
    // index it invites a search, or after a search that found nothing, says so and suggests
    // describing the picture in words.
    private void UpdateEmptyState()
    {
        if (_semanticSearch.GetStatus() is not { IsAvailable: true, IndexedCount: > 0 })
        {
            EmptyStateTitle.Text = Strings.SemanticSearchEmptyTitle;
            EmptyStateHint.Text = Strings.SemanticSearchEmptyState;
        }
        else if (_emptySearchQuery is { } query)
        {
            EmptyStateTitle.Text = Strings.Format(nameof(Strings.SemanticSearchNoPhotosMatchFormat), query);
            EmptyStateHint.Text = Strings.SemanticSearchNoPhotosMatchHint;
        }
        else
        {
            EmptyStateTitle.Text = Strings.SemanticSearchReadyTitle;
            EmptyStateHint.Text = Strings.SemanticSearchReadyHint;
        }
    }

    private void UpdateResultState()
    {
        if (_results.Count == 0)
            UpdateEmptyState();
        EmptyState.Visibility = _results.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        ResultsList.Visibility = _results.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        OpenResultButton.IsEnabled = SelectedResult is not null;
        RevealResultButton.IsEnabled = SelectedResult is not null;
        MoreLikeThisButton.IsEnabled = SelectedResult is not null;
    }

    private void SetStatus(string message, SearchStatus status)
    {
        StatusText.Text = message;
        StatusDot.ShowStatus(status switch
        {
            SearchStatus.Busy => "AccentBrush",
            SearchStatus.Warning => "YellowBrush",
            SearchStatus.Error => "RedBrush",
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

    private void CancelAndDisposeAfterIndexing()
    {
        _isClosed = true;
        var indexCancellation = _indexCancellation;
        var indexTask = _indexTask;
        indexCancellation?.Cancel();

        if (indexTask is null || indexTask.IsCompleted)
        {
            indexCancellation?.Dispose();
            if (_ownsSemanticSearch)
                _semanticSearch.Dispose();
            return;
        }

        _ = indexTask.ContinueWith(
            _ =>
            {
                indexCancellation?.Dispose();
                if (_ownsSemanticSearch)
                    _semanticSearch.Dispose();
            },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private static bool IsSemanticOperationFailure(Exception ex)
        => ex is IOException
            or UnauthorizedAccessException
            or System.Security.SecurityException
            or ArgumentException
            or InvalidOperationException
            or NotSupportedException
            or SqliteException
            or OnnxRuntimeException;

    private enum SearchStatus
    {
        Ready,
        Busy,
        Warning,
        Error
    }
}
