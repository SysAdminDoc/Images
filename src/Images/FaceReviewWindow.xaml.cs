using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using ImageMagick;
using Images.Localization;
using Images.Services;
using Images.ViewModels;
using Microsoft.Extensions.Logging;

namespace Images;

public partial class FaceReviewWindow : Window, INotifyPropertyChanged
{
    internal const int MaximumFolderImages = 100;
    private const int MaximumNameSuggestions = 6;
    private static readonly ILogger _log = Log.Get(nameof(FaceReviewWindow));
    private readonly string? _currentPath;
    private readonly IReadOnlyList<string> _folderPaths;
    private readonly Func<IReadOnlyList<string>, CancellationToken, FaceReviewAnalysis> _analyze;
    private readonly Func<IReadOnlyList<FaceReviewCandidate>, IReadOnlyList<FaceReviewEntry>, FaceReviewMergeResult> _merge;
    private readonly Func<IReadOnlyList<string>> _loadCatalogPeople;
    private readonly Func<string, IReadOnlyList<string>> _findPhotosOfPerson;
    private readonly TimedUndo _statusUndo = new();
    private IReadOnlyList<string> _catalogPeople = [];
    private CancellationTokenSource? _analysisCts;
    private FaceReviewItemViewModel? _selectedItem;
    private ImageSource? _selectedImageSource;
    private double _selectedImageWidth = 1;
    private double _selectedImageHeight = 1;
    private string _statusText;
    private string _reviewSummary;
    private string _mergeGateText;
    private bool _isBusy;
    private bool _closed;

    public FaceReviewWindow()
        : this(null, [], null, null)
    {
    }

    internal FaceReviewWindow(
        string? currentPath,
        IReadOnlyList<string>? folderPaths,
        Func<IReadOnlyList<string>, CancellationToken, FaceReviewAnalysis>? analyze,
        Func<IReadOnlyList<FaceReviewCandidate>, IReadOnlyList<FaceReviewEntry>, FaceReviewMergeResult>? merge,
        Func<IReadOnlyList<string>>? catalogPeople = null,
        Func<string, IReadOnlyList<string>>? photosOfPerson = null)
    {
        _currentPath = string.IsNullOrWhiteSpace(currentPath) ? null : currentPath;
        _folderPaths = folderPaths ?? [];
        _analyze = analyze ?? ((paths, cancellationToken) => FaceReviewService.Analyze(
            paths,
            cancellationToken: cancellationToken));
        _merge = merge ?? FaceReviewService.MergeReviewedRegions;
        _loadCatalogPeople = catalogPeople ?? FaceReviewService.CatalogPersonTags;
        _findPhotosOfPerson = photosOfPerson ?? FaceReviewService.CatalogPhotosOf;
        _statusText = Strings.Get("FaceReviewReadyStatus");
        _reviewSummary = Strings.Get("FaceReviewNoRegions");
        _mergeGateText = Strings.Get("FaceReviewNoRegions");

        InitializeComponent();
        DataContext = this;
        var view = CollectionViewSource.GetDefaultView(Items);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(FaceReviewItemViewModel.ClusterLabel)));
        FaceList.ItemsSource = view;
        AnalyzeCurrentButton.IsEnabled = _currentPath is not null;
        AnalyzeFolderButton.IsEnabled = _folderPaths.Count > 0;
        CancelButton.IsEnabled = false;
        MergeButton.IsEnabled = false;
        StatusUndoButton.DataContext = _statusUndo;

        Loaded += async (_, _) =>
        {
            _ = LoadCatalogPeopleAsync();
            if (_currentPath is not null && Items.Count == 0)
                await AnalyzeAsync([_currentPath]);
        };
        Closing += (_, _) =>
        {
            _closed = true;
            _statusUndo.Expire();
            CancelAnalysis();
        };
        SourceInitialized += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            WindowChrome.ApplyDarkCaption(hwnd);
        };
    }

    public ObservableCollection<FaceReviewItemViewModel> Items { get; } = [];
    public ObservableCollection<FaceReviewOverlayItem> Overlays { get; } = [];

    /// <summary>Known names that fit what is typed in the name box.</summary>
    public ObservableCollection<string> NameSuggestions { get; } = [];

    public bool HasNameSuggestions => NameSuggestions.Count > 0;

    internal TimedUndo StatusUndo => _statusUndo;

    /// <summary>The last Undo started from the status bar, for tests to wait on.</summary>
    internal Task LastUndo { get; private set; } = Task.CompletedTask;

    public FaceReviewItemViewModel? SelectedItem
    {
        get => _selectedItem;
        private set
        {
            if (ReferenceEquals(_selectedItem, value)) return;
            _selectedItem = value;
            Raise(nameof(SelectedItem));
            RenderSelection();
            RefreshNameSuggestions();
        }
    }

    public ImageSource? SelectedImageSource
    {
        get => _selectedImageSource;
        private set { _selectedImageSource = value; Raise(nameof(SelectedImageSource)); }
    }

    public double SelectedImageWidth
    {
        get => _selectedImageWidth;
        private set { _selectedImageWidth = Math.Max(1, value); Raise(nameof(SelectedImageWidth)); }
    }

    public double SelectedImageHeight
    {
        get => _selectedImageHeight;
        private set { _selectedImageHeight = Math.Max(1, value); Raise(nameof(SelectedImageHeight)); }
    }

    public string StatusText
    {
        get => _statusText;
        private set { _statusText = value; Raise(nameof(StatusText)); }
    }

    public string ReviewSummary
    {
        get => _reviewSummary;
        private set { _reviewSummary = value; Raise(nameof(ReviewSummary)); }
    }

    public string MergeGateText
    {
        get => _mergeGateText;
        private set { _mergeGateText = value; Raise(nameof(MergeGateText)); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private async void AnalyzeCurrentButton_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPath is not null)
            await AnalyzeAsync([_currentPath]);
    }

    private async void AnalyzeFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var paths = _folderPaths
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(MaximumFolderImages)
            .ToArray();
        await AnalyzeAsync(paths);
    }

    internal async Task AnalyzeAsync(IReadOnlyList<string> paths)
    {
        if (_isBusy || paths.Count == 0) return;
        using var analysisCts = new CancellationTokenSource();
        _analysisCts = analysisCts;
        SetBusy(true);
        StatusText = Strings.FormatPlural("FaceReviewAnalyzingStatusFormat", paths.Count);
        try
        {
            var analysis = await Task.Run(
                () => _analyze(paths, analysisCts.Token),
                analysisCts.Token);
            analysisCts.Token.ThrowIfCancellationRequested();
            if (_closed) return;

            foreach (var item in Items)
                item.ReviewChanged -= Item_ReviewChanged;
            Items.Clear();
            foreach (var candidate in analysis.Candidates)
            {
                var item = new FaceReviewItemViewModel(candidate);
                item.ReviewChanged += Item_ReviewChanged;
                Items.Add(item);
            }
            CollectionViewSource.GetDefaultView(Items).Refresh();
            RefreshSameNameFlags();
            FaceList.SelectedIndex = Items.Count > 0 ? 0 : -1;
            RefreshNameSuggestions();
            StatusText = CloudFileState.WithNote(
                analysis.Failures.Count == 0
                    ? Strings.Format(
                        "FaceReviewAnalyzedStatusFormat",
                        Strings.FormatPlural("FaceReviewAnalyzedRegionsFormat", Items.Count),
                        Strings.FormatPlural("FaceReviewAnalyzedImagesFormat", paths.Count))
                    : Strings.Format(
                        "FaceReviewAnalyzedWithFailuresStatusFormat",
                        Strings.FormatPlural("FaceReviewAnalyzedRegionsFormat", Items.Count),
                        Strings.FormatPlural("FaceReviewAnalyzedImagesFormat", analysis.Failures.Count)),
                analysis.LeftInCloudCount);
            RefreshGate();
        }
        catch (OperationCanceledException) when (analysisCts.IsCancellationRequested)
        {
            if (!_closed)
                StatusText = Strings.Get("FaceReviewAnalyzeCanceled");
        }
        catch (Exception ex)
        {
            if (!_closed)
                StatusText = Strings.Format("FaceReviewAnalyzeFailedFormat", ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_analysisCts, analysisCts))
                _analysisCts = null;
            if (!_closed) SetBusy(false);
        }
    }

    internal void CancelAnalysis()
    {
        if (_analysisCts is { IsCancellationRequested: false } analysisCts)
        {
            analysisCts.Cancel();
            if (!_closed)
                StatusText = Strings.Get("FaceReviewAnalyzeCanceled");
        }
    }

    private void FaceList_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => SelectedItem = FaceList.SelectedItem as FaceReviewItemViewModel;

    private void AcceptButton_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedItem is null) return;
        SelectedItem.Decision = FaceReviewDecision.Accepted;
        NameBox.Focus();
    }

    private void RejectButton_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedItem is null) return;
        SelectedItem.Decision = FaceReviewDecision.Rejected;
    }

    private void AcceptGroupButton_Click(object sender, RoutedEventArgs e) => AcceptGroup();

    /// <summary>
    /// Accepts every face in the selected face's cluster and gives each the name typed for it. A
    /// face outside any cluster is a group of its own.
    /// </summary>
    internal void AcceptGroup()
    {
        if (SelectedItem is not { } selected) return;
        var name = selected.Name.Trim();
        var group = selected.Candidate.ClusterId is { } clusterId
            ? Items.Where(item => item.Candidate.ClusterId == clusterId).ToList()
            : [selected];
        foreach (var item in group)
        {
            if (name.Length > 0)
                item.Name = name;
            item.Decision = FaceReviewDecision.Accepted;
        }

        StatusText = name.Length > 0
            ? Strings.FormatPlural("FaceReviewGroupAcceptedNamedFormat", group.Count, group.Count, selected.ClusterLabel, name)
            : Strings.FormatPlural("FaceReviewGroupAcceptedFormat", group.Count, group.Count, selected.ClusterLabel);
    }

    private void NameSuggestion_Click(object sender, RoutedEventArgs e)
    {
        if (SelectedItem is null || (sender as FrameworkElement)?.DataContext is not string name) return;
        SelectedItem.Name = name;
        NameBox.Focus();
        NameBox.CaretIndex = NameBox.Text.Length;
    }

    /// <summary>Reads the people the catalog knows, for the name box to offer.</summary>
    internal async Task LoadCatalogPeopleAsync()
    {
        try
        {
            var people = await Task.Run(_loadCatalogPeople);
            if (_closed) return;
            _catalogPeople = people;
            RefreshNameSuggestions();
        }
        catch (Exception ex)
        {
            // The suggestions are a convenience; the name box still takes any name.
            _log.LogWarning(ex, "Could not read the people the catalog knows");
        }
    }

    private async void RenameButton_Click(object sender, RoutedEventArgs e)
        => await RenamePersonAsync(RenameFromBox.Text, RenameToBox.Text);

    /// <summary>
    /// Renames a person on every face this review named, in the folder's photos and the catalog's
    /// photos of them, and offers Undo. A new name that is already someone's merges the two.
    /// </summary>
    internal async Task RenamePersonAsync(string oldName, string newName)
    {
        if (_isBusy) return;
        var from = oldName?.Trim() ?? "";
        var to = newName?.Trim() ?? "";
        if (from.Length == 0 || to.Length == 0)
        {
            StatusText = Strings.Get("FaceReviewRenameNeedsNames");
            return;
        }

        SetBusy(true);
        StatusText = Strings.Format("FaceReviewRenamingFormat", from, to);
        try
        {
            var photos = _folderPaths.Concat(Items.Select(item => item.Candidate.Key.SourcePath)).ToArray();
            var rename = await Task.Run(() => FaceReviewService.RenamePerson(
                photos.Concat(_findPhotosOfPerson(from)),
                from,
                to));
            if (_closed) return;

            // The open review follows, or merging it afterwards would write the old name back.
            var renamedItems = Items
                .Where(item => string.Equals(item.Name.Trim(), from, StringComparison.OrdinalIgnoreCase))
                .Select(item => (Item: item, Name: item.Name))
                .ToList();
            foreach (var (item, _) in renamedItems)
                item.Name = to;

            if (rename.RenamedFaces == 0 && renamedItems.Count == 0)
            {
                StatusText = Strings.Format("FaceReviewRenameNoneFormat", from);
                return;
            }

            StatusText = rename.FailedSidecars == 0
                ? Strings.Format(
                    "FaceReviewRenamedFormat",
                    from,
                    to,
                    Strings.FormatPlural("FaceReviewSavedFacesFormat", rename.RenamedFaces),
                    Strings.FormatPlural("FaceReviewSidecarsFormat", rename.Sidecars.Count),
                    renamedItems.Count)
                : Strings.Format(
                    "FaceReviewRenamedWithFailuresFormat",
                    from,
                    to,
                    Strings.FormatPlural("FaceReviewSavedFacesFormat", rename.RenamedFaces),
                    Strings.FormatPlural("FaceReviewSidecarsFormat", rename.FailedSidecars));
            _statusUndo.Offer(() => LastUndo = UndoRenameAsync(rename, renamedItems));
        }
        catch (Exception ex)
        {
            if (!_closed)
                StatusText = Strings.Format("FaceReviewRenameFailedFormat", ex.Message);
        }
        finally
        {
            if (!_closed) SetBusy(false);
        }
    }

    private async Task UndoRenameAsync(
        FaceRenameResult rename,
        IReadOnlyList<(FaceReviewItemViewModel Item, string Name)> renamedItems)
    {
        var (restored, skipped) = await Task.Run(() => FaceReviewService.UndoRename(rename));
        if (_closed) return;
        foreach (var (item, name) in renamedItems)
        {
            if (string.Equals(item.Name, rename.NewName, StringComparison.Ordinal))
                item.Name = name;
        }

        StatusText = skipped == 0
            ? Strings.Format("FaceReviewRenameUndoneFormat", rename.OldName)
            : Strings.FormatPlural("FaceReviewRenameUndonePartialFormat", restored, restored, skipped);
    }

    private async void MergeButton_Click(object sender, RoutedEventArgs e)
    {
        if (_isBusy) return;
        var candidates = Items.Select(item => item.Candidate).ToArray();
        var reviews = Items.Select(item => item.ToReview()).ToArray();
        if (!FaceReviewService.CanMerge(candidates, reviews, out var gate))
        {
            StatusText = gate;
            RefreshGate();
            return;
        }

        SetBusy(true);
        StatusText = Strings.Get("FaceReviewMergingStatus");
        try
        {
            var result = await Task.Run(() => _merge(candidates, reviews));
            if (!_closed)
                StatusText = result.Message;
        }
        finally
        {
            if (!_closed) SetBusy(false);
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void CancelButton_Click(object sender, RoutedEventArgs e) => CancelAnalysis();

    private void Item_ReviewChanged(object? sender, EventArgs e)
    {
        RefreshGate();
        RenderOverlays();
        RefreshSameNameFlags();
        RefreshNameSuggestions();
    }

    private void RefreshSameNameFlags()
    {
        var flagged = FaceReviewService.SameNameInOnePhoto(Items.Select(item => item.ToReview()));
        foreach (var item in Items)
            item.SameNameInPhoto = flagged.Contains(item.Candidate.Key);
    }

    private void RefreshNameSuggestions()
    {
        var selected = SelectedItem;
        IReadOnlyList<string> matches = [];
        if (selected is not null)
        {
            var names = FaceReviewService.SuggestedNames(
                Items.Where(item => !ReferenceEquals(item, selected) && item.Decision == FaceReviewDecision.Accepted)
                    .Select(item => (string?)item.Name)
                    .Concat(Items.Select(item => item.Candidate.KnownName)),
                _catalogPeople);
            matches = FaceReviewService.MatchNames(names, selected.Name, MaximumNameSuggestions);
        }

        if (NameSuggestions.SequenceEqual(matches, StringComparer.Ordinal)) return;
        NameSuggestions.Clear();
        foreach (var name in matches)
            NameSuggestions.Add(name);
        Raise(nameof(HasNameSuggestions));
    }

    private void RefreshGate()
    {
        var candidates = Items.Select(item => item.Candidate).ToArray();
        var reviews = Items.Select(item => item.ToReview()).ToArray();
        var canMerge = FaceReviewService.CanMerge(candidates, reviews, out var reason);
        var accepted = Items.Count(item => item.Decision == FaceReviewDecision.Accepted);
        var rejected = Items.Count(item => item.Decision == FaceReviewDecision.Rejected);
        var pending = Items.Count - accepted - rejected;
        ReviewSummary = Items.Count == 0
            ? Strings.Get("FaceReviewNoRegions")
            : Strings.Format("FaceReviewSummaryFormat", Items.Count, accepted, rejected, pending);
        MergeGateText = reason;
        MergeButton.IsEnabled = canMerge && !_isBusy;
    }

    private void SetBusy(bool busy)
    {
        _isBusy = busy;
        AnalyzeCurrentButton.IsEnabled = !busy && _currentPath is not null;
        AnalyzeFolderButton.IsEnabled = !busy && _folderPaths.Count > 0;
        CancelButton.IsEnabled = busy && _analysisCts is not null;
        FaceList.IsEnabled = !busy;
        RenameButton.IsEnabled = !busy;
        RefreshGate();
    }

    private void RenderSelection()
    {
        var selected = SelectedItem;
        PreviewEmptyState.Visibility = selected is null ? Visibility.Visible : Visibility.Collapsed;
        PreviewPanel.Visibility = selected is null ? Visibility.Collapsed : Visibility.Visible;
        if (selected is null)
        {
            SelectedImageSource = null;
            Overlays.Clear();
            return;
        }

        try
        {
            SelectedImageSource = ImageLoader.LoadPreviewImage(selected.Candidate.Key.SourcePath, 1600);
            using var image = MagickSafeReader.Read(
                selected.Candidate.Key.SourcePath,
                new MagickReadSettings { FrameIndex = 0, FrameCount = 1 });
            image.AutoOrient();
            SelectedImageWidth = image.Width;
            SelectedImageHeight = image.Height;
            selected.Thumbnail ??= BuildFaceThumbnail(
                SelectedImageSource as BitmapSource,
                selected.Candidate.Detection,
                SelectedImageWidth,
                SelectedImageHeight);
            RenderOverlays();
        }
        catch (Exception ex)
        {
            StatusText = Strings.Format("FaceReviewPreviewFailedFormat", ex.Message);
            SelectedImageSource = null;
            Overlays.Clear();
        }
    }

    private void RenderOverlays()
    {
        Overlays.Clear();
        if (SelectedItem is null) return;
        foreach (var item in Items.Where(item => string.Equals(
                     item.Candidate.Key.SourcePath,
                     SelectedItem.Candidate.Key.SourcePath,
                     StringComparison.OrdinalIgnoreCase)))
        {
            var face = item.Candidate.Detection;
            var selected = ReferenceEquals(item, SelectedItem);
            Overlays.Add(new FaceReviewOverlayItem(
                face.X,
                face.Y,
                face.Width,
                face.Height,
                item.Decision,
                selected,
                selected ? 5 : 3));
        }
    }

    private static BitmapSource? BuildFaceThumbnail(
        BitmapSource? source,
        FaceDetection face,
        double sourceWidth,
        double sourceHeight)
    {
        if (source is null || sourceWidth <= 0 || sourceHeight <= 0) return null;
        var scaleX = source.PixelWidth / sourceWidth;
        var scaleY = source.PixelHeight / sourceHeight;
        var paddingX = face.Width * 0.18;
        var paddingY = face.Height * 0.18;
        var left = Math.Clamp((int)Math.Floor((face.X - paddingX) * scaleX), 0, source.PixelWidth - 1);
        var top = Math.Clamp((int)Math.Floor((face.Y - paddingY) * scaleY), 0, source.PixelHeight - 1);
        var right = Math.Clamp((int)Math.Ceiling((face.X + face.Width + paddingX) * scaleX), left + 1, source.PixelWidth);
        var bottom = Math.Clamp((int)Math.Ceiling((face.Y + face.Height + paddingY) * scaleY), top + 1, source.PixelHeight);
        var cropped = new CroppedBitmap(source, new Int32Rect(left, top, right - left, bottom - top));
        cropped.Freeze();
        return cropped;
    }

    private void Raise(string propertyName) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
}

public sealed class FaceReviewItemViewModel : ObservableObject
{
    private FaceReviewDecision _decision;
    private string _name = string.Empty;
    private BitmapSource? _thumbnail;
    private bool _sameNameInPhoto;

    public FaceReviewItemViewModel(FaceReviewCandidate candidate)
    {
        Candidate = candidate;
        _name = candidate.KnownName ?? string.Empty;
    }

    public FaceReviewCandidate Candidate { get; }
    public string SourceFileName => Path.GetFileName(Candidate.Key.SourcePath);
    public string DisplayName => Strings.Format("FaceReviewRegionFormat", SourceFileName, Candidate.Key.FaceIndex + 1);
    public string ConfidenceText => Strings.Format("FaceReviewConfidenceFormat", Candidate.Detection.Confidence);
    public string ClusterLabel => Candidate.ClusterId is { } id
        ? Strings.Format("FaceReviewClusterFormat", id)
        : Strings.Get("FaceReviewUnclustered");
    public string QualityText
    {
        get
        {
            var quality = Candidate.QualityNote ?? Candidate.EmbeddingQuality.ToString();
            if (Candidate.CullingHint is not { } hint) return quality;
            var signals = hint.ReviewHints.Count == 0
                ? Strings.Get("FaceReviewNoCullingHints")
                : string.Join("; ", hint.ReviewHints);
            return $"{quality}. {signals}. Local sharpness {hint.LocalSharpness:0.0000}. Review hint only; no automatic culling.";
        }
    }

    public FaceReviewDecision Decision
    {
        get => _decision;
        set
        {
            if (!Set(ref _decision, value)) return;
            Raise(nameof(DecisionText));
            ReviewChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public string Name
    {
        get => _name;
        set
        {
            if (!Set(ref _name, value ?? string.Empty)) return;
            ReviewChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public BitmapSource? Thumbnail
    {
        get => _thumbnail;
        set => Set(ref _thumbnail, value);
    }

    /// <summary>Another face in the same photo has this name too.</summary>
    public bool SameNameInPhoto
    {
        get => _sameNameInPhoto;
        set => Set(ref _sameNameInPhoto, value);
    }

    public string DecisionText => Decision switch
    {
        FaceReviewDecision.Accepted => Strings.Get("FaceReviewAccepted"),
        FaceReviewDecision.Rejected => Strings.Get("FaceReviewRejected"),
        _ => Strings.Get("FaceReviewPending"),
    };

    public event EventHandler? ReviewChanged;

    public FaceReviewEntry ToReview() => new(Candidate.Key, Decision, Name);

    public override string ToString() => SameNameInPhoto
        ? $"{DisplayName}, {DecisionText}, {Strings.Get("FaceReviewSameNameInPhoto")}"
        : $"{DisplayName}, {DecisionText}";
}

public sealed record FaceReviewOverlayItem(
    double X,
    double Y,
    double Width,
    double Height,
    FaceReviewDecision Decision,
    bool IsSelected,
    double Thickness);
