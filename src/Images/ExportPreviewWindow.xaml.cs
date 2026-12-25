using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Images.Controls;
using Images.Localization;
using Images.Services;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Images;

public partial class ExportPreviewWindow : Window
{
    private readonly ExportPreviewService _previewService;
    private readonly Func<BitmapSource, string?, ExportPreviewRequest, CancellationToken, ExportPreviewResult> _buildPreview;
    private readonly Func<ExportEncoderKind, ExportEncoderStatus> _inspectEncoder;
    private ExportEncoderStatus? _activeEncoder;
    private readonly BitmapSource _source;
    private readonly string? _sourcePath;
    private readonly ExportOriginal? _original;
    private readonly ObservableCollection<string> _warnings = [];
    private CancellationTokenSource? _previewCts;
    private int _previewGeneration;
    private bool _loadingPreset;
    private bool _hasPreview;
    private bool _syncingCanvases;
    private bool _differenceMode;
    private readonly bool _scoringAvailable;
    private readonly DispatcherTimer? _qualityPreviewDelay;
    private CancellationTokenSource? _scoreCts;
    private BitmapSource? _previewImage;

    /// <param name="original">The file to export from, with its saved edits. Null exports the picture on screen.</param>
    public ExportPreviewWindow(BitmapSource source, string? sourcePath, string initialExtension, ExportOriginal? original = null)
        : this(source, sourcePath, initialExtension, buildPreview: null, inspectEncoder: null, original: original)
    {
    }

    internal ExportPreviewWindow(
        BitmapSource source,
        string? sourcePath,
        string initialExtension,
        Func<BitmapSource, string?, ExportPreviewRequest, CancellationToken, ExportPreviewResult>? buildPreview,
        Func<ExportEncoderKind, ExportEncoderStatus>? inspectEncoder = null,
        ExportOriginal? original = null)
    {
        _loadingPreset = true;
        _original = original;
        _inspectEncoder = inspectEncoder ?? ExportEncoderRuntime.Inspect;
        _previewService = new ExportPreviewService(planC2paExport: null, _inspectEncoder, encoderRunner: null);
        InitializeComponent();

        _source = source ?? throw new ArgumentNullException(nameof(source));
        _sourcePath = string.IsNullOrWhiteSpace(sourcePath) ? null : sourcePath;
        _buildPreview = buildPreview ?? BuildPreviewCore;

        OriginalCanvas.Source = _source;
        ShowExportSource(fromOriginal: _original is not null);
        WarningsList.ItemsSource = _warnings;
        PresetCombo.ItemsSource = ExportPreviewPreset.Defaults;
        PresetCombo.DisplayMemberPath = nameof(ExportPreviewPreset.Name);
        PresetCombo.SelectedItem = PickInitialPreset(initialExtension);
        ApplyPreset(PresetCombo.SelectedItem as ExportPreviewPreset ?? ExportPreviewPreset.Defaults[0]);
        SourceText.Text = _sourcePath is null
            ? Strings.ExportPreviewSubtitleGeneric
            : Strings.Format(nameof(Strings.ExportPreviewSubtitleFormat), Path.GetFileName(_sourcePath));

        SourceInitialized += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            WindowChrome.ApplyDarkCaption(hwnd);
        };

        Loaded += async (_, _) => await BuildPreviewAsync();
        Closed += (_, _) =>
        {
            CancelActivePreview();
            CancelScoring();
        };

        // V50-23: with the score tools staged, a quality change builds and scores a new preview on
        // its own once the slider settles; without them the window works as before.
        _scoringAvailable = buildPreview is null && PerceptualScoreService.IsAvailable();
        if (_scoringAvailable)
        {
            ScoreText.Visibility = Visibility.Visible;
            ScoreText.ToolTip = Strings.ExportPreviewScoresHint;
            _qualityPreviewDelay = new DispatcherTimer(TimeSpan.FromMilliseconds(350), DispatcherPriority.Background, async (_, _) =>
            {
                _qualityPreviewDelay!.Stop();
                await BuildPreviewAsync();
            }, Dispatcher);
            _qualityPreviewDelay.Stop();
        }

        // V50-22: best-of needs SSIMULACRA2. Without it the section stays hidden and export is as before.
        if (buildPreview is null && BestOfExport.IsAvailable())
            BestOfSection.Visibility = Visibility.Visible;
        BestOfList.ItemsSource = _bestOfTries;
        Closed += (_, _) => _bestOfCts?.Cancel();
    }

    private readonly ObservableCollection<BestOfCandidate> _bestOfTries = [];
    private CancellationTokenSource? _bestOfCts;

    private async void BestOfButton_Click(object sender, RoutedEventArgs e)
        => await RunBestOfAsync();

    private void BestOfStopButton_Click(object sender, RoutedEventArgs e)
        => _bestOfCts?.Cancel();

    /// <summary>
    /// V50-22: tries every format at stepped qualities off the window's thread, lists each try as
    /// it lands, then sets the format and quality to the smallest that kept the score, so Save copy
    /// writes that file.
    /// </summary>
    internal async Task RunBestOfAsync(BestOfScorer? score = null)
    {
        if (!double.TryParse(BestOfTargetBox.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var target) || target is < 1 or > 100)
        {
            SetStatus(Strings.ExportPreviewBestOfInvalid, ExportPreviewStatus.Warning);
            return;
        }

        var request = ReadRequest();
        var settings = ReadEncoderSettings() with { WebPLossless = false, AvifLossless = false, JxlLossless = false };
        _bestOfCts?.Cancel();
        using var cts = new CancellationTokenSource();
        _bestOfCts = cts;
        _bestOfTries.Clear();
        SetBusy(true);
        BestOfStopButton.Visibility = Visibility.Visible;
        SetStatus(Strings.ExportPreviewBestOfRunning, ExportPreviewStatus.Busy);
        var progress = new Progress<BestOfCandidate>(candidate =>
        {
            if (ReferenceEquals(_bestOfCts, cts))
                _bestOfTries.Add(candidate);
        });

        try
        {
            var result = await Task.Run(() =>
            {
                using var prepared = ImageExportService.PrepareBase(_source, _original, request.MaxWidth, request.MaxHeight, out var regions);
                return BestOfExport.Run(prepared, regions, request.KeepMetadata, target, settings, cts.Token, progress, _inspectEncoder, score: score);
            }, cts.Token);

            _bestOfTries.Clear();
            foreach (var candidate in result.Tried)
                _bestOfTries.Add(candidate);

            if (result.Winner is null)
            {
                SetStatus(Strings.Format(nameof(Strings.ExportPreviewBestOfNoneFormat), target.ToString("0.#", CultureInfo.CurrentCulture)), ExportPreviewStatus.Warning);
                return;
            }

            var winner = result.Winner;
            ApplyEncoderSettings(settings);
            ExtensionBox.Text = winner.Extension;
            QualitySlider.Value = winner.Quality;
            _qualityPreviewDelay?.Stop();
            SetBusy(false);
            await BuildPreviewAsync();
            SetStatus(Strings.Format(
                nameof(Strings.ExportPreviewBestOfWinnerFormat),
                winner.Format,
                winner.Quality,
                ExportSizeLimit.Describe(winner.Bytes),
                winner.Score?.ToString("0.0", CultureInfo.CurrentCulture) ?? Strings.ExportPreviewBestOfNoScore,
                target.ToString("0.#", CultureInfo.CurrentCulture)), ExportPreviewStatus.Ready);
        }
        catch (OperationCanceledException)
        {
            SetStatus(Strings.ExportPreviewBestOfCanceled, ExportPreviewStatus.Warning);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException or ImageMagick.MagickException or AggregateException)
        {
            SetStatus(Strings.Format(nameof(Strings.ExportPreviewBestOfFailedFormat), ex.GetBaseException().Message), ExportPreviewStatus.Error);
        }
        finally
        {
            if (ReferenceEquals(_bestOfCts, cts))
                _bestOfCts = null;
            BestOfStopButton.Visibility = Visibility.Collapsed;
            SetBusy(false);
        }
    }

    private ExportPreviewPreset PickInitialPreset(string initialExtension)
    {
        var normalized = RenameService.NormalizeExtension(initialExtension);
        return ExportPreviewPreset.Defaults.FirstOrDefault(
                   preset => preset.Extension.Equals(normalized, StringComparison.OrdinalIgnoreCase))
               ?? ExportPreviewPreset.Defaults[0];
    }

    private async void PreviewButton_Click(object sender, RoutedEventArgs e)
        => await BuildPreviewAsync();

    private async void SaveCopyButton_Click(object sender, RoutedEventArgs e)
    {
        if (!KeepUnderIsValid())
            return;

        var request = ReadRequest();
        if (!_hasPreview)
            await BuildPreviewAsync();
        if (!_hasPreview)
            return;

        var stem = _sourcePath is null
            ? "image"
            : Path.GetFileNameWithoutExtension(_sourcePath);
        var dialog = new SaveFileDialog
        {
            Title = Strings.ExportPreviewSaveDialogTitle,
            FileName = stem + "_export" + request.Extension,
            Filter = ImageExportService.ExportFilter,
            DefaultExt = request.Extension.TrimStart('.'),
            AddExtension = true,
            InitialDirectory = _sourcePath is null ? null : Path.GetDirectoryName(_sourcePath)
        };

        if (dialog.ShowDialog(this) != true)
            return;

        try
        {
            var targetPath = ImageExportService.ResolveWritablePath(dialog.FileName);
            if (_sourcePath is not null && PathsReferToSameFile(targetPath, _sourcePath))
            {
                SetStatus(Strings.ExportPreviewChooseDifferentFilename, ExportPreviewStatus.Warning);
                return;
            }

            SetBusy(true);
            SetStatus(Strings.Format(nameof(Strings.ExportPreviewSavingFormat), Path.GetFileName(targetPath)), ExportPreviewStatus.Busy);
            var result = await Task.Run(() => ImageExportService.SaveWithC2paHandoff(
                _source,
                _sourcePath,
                targetPath,
                (uint)request.Quality,
                request.MaxWidth,
                request.MaxHeight,
                planC2paExport: null,
                request.Encoder,
                original: _original,
                keepMetadata: request.KeepMetadata,
                maxBytes: request.MaxBytes));
            SetStatus(
                result.SizeFit is { } fit
                    ? Strings.Format(
                        nameof(Strings.ExportPreviewSavedUnderLimitFormat),
                        result.OutputPath,
                        fit.Quality,
                        fit.Width,
                        fit.Height,
                        ExportSizeLimit.Describe(fit.Bytes.LongLength),
                        result.C2paHandoff.Summary)
                    : Strings.Format(nameof(Strings.ExportPreviewSavedWithC2paFormat), result.OutputPath, result.C2paHandoff.Summary),
                result.C2paHandoff.RequiresAttention ? ExportPreviewStatus.Warning : ExportPreviewStatus.Ready);
        }
        catch (ExportSizeLimitException ex)
        {
            SetStatus(ex.Message, ExportPreviewStatus.Warning);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException or ImageMagick.MagickException)
        {
            SetStatus(Strings.Format(nameof(Strings.ExportPreviewSaveFailedFormat), ex.Message), ExportPreviewStatus.Error);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void PresetCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingPreset)
            return;

        if (PresetCombo.SelectedItem is ExportPreviewPreset preset)
            ApplyPreset(preset);
    }

    private void QualitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (QualityText is not null)
            QualityText.Text = ((int)Math.Round(e.NewValue)).ToString(CultureInfo.InvariantCulture);
        SettingsChanged(sender, e);
    }

    private void EncoderSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        var valueText = ReferenceEquals(sender, PngLevelSlider) ? PngLevelText
            : ReferenceEquals(sender, WebPEffortSlider) ? WebPEffortText
            : ReferenceEquals(sender, AvifSpeedSlider) ? AvifSpeedText
            : ReferenceEquals(sender, JxlEffortSlider) ? JxlEffortText
            : null;
        if (valueText is not null)
            valueText.Text = ((int)Math.Round(e.NewValue)).ToString(CultureInfo.InvariantCulture);
        SettingsChanged(sender, e);
    }

    private void ExtensionBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateEncoderControls(ExtensionBox.Text);
        SettingsChanged(sender, e);
    }

    /// <summary>Shows the controls of the chosen format's encoder, or nothing when it isn't staged.</summary>
    private void UpdateEncoderControls(string extension)
    {
        var kind = ExportEncoderRuntime.KindForExtension(RenameService.NormalizeExtension(extension));
        var status = kind is null ? null : _inspectEncoder(kind.Value);
        _activeEncoder = status is { Available: true } ? status : null;

        EncoderControls.Visibility = _activeEncoder is null ? Visibility.Collapsed : Visibility.Visible;
        PngEncoderControls.Visibility = VisibleFor(ExportEncoderKind.Oxipng);
        WebPEncoderControls.Visibility = VisibleFor(ExportEncoderKind.Cwebp);
        AvifEncoderControls.Visibility = VisibleFor(ExportEncoderKind.Avifenc);
        JxlEncoderControls.Visibility = VisibleFor(ExportEncoderKind.Cjxl);
        EncoderText.Text = _activeEncoder is null
            ? ""
            : Strings.Format(nameof(Strings.ExportPreviewEncoderFormat), _activeEncoder.Pin.Name, _activeEncoder.Pin.Version);
    }

    private Visibility VisibleFor(ExportEncoderKind kind)
        => _activeEncoder?.Pin.Kind == kind ? Visibility.Visible : Visibility.Collapsed;

    private void ApplyEncoderSettings(ExportEncoderSettings settings)
    {
        PngLevelSlider.Value = settings.PngOptimizationLevel;
        PngLevelText.Text = settings.PngOptimizationLevel.ToString(CultureInfo.InvariantCulture);
        WebPLosslessCheck.IsChecked = settings.WebPLossless;
        WebPEffortSlider.Value = settings.WebPEffort;
        WebPEffortText.Text = settings.WebPEffort.ToString(CultureInfo.InvariantCulture);
        AvifLosslessCheck.IsChecked = settings.AvifLossless;
        AvifSpeedSlider.Value = settings.AvifSpeed;
        AvifSpeedText.Text = settings.AvifSpeed.ToString(CultureInfo.InvariantCulture);
        AvifChromaCombo.SelectedIndex = settings.AvifChroma == AvifChromaSubsampling.Yuv444 ? 1 : 0;
        JxlLosslessCheck.IsChecked = settings.JxlLossless;
        JxlEffortSlider.Value = settings.JxlEffort;
        JxlEffortText.Text = settings.JxlEffort.ToString(CultureInfo.InvariantCulture);
    }

    private ExportEncoderSettings ReadEncoderSettings()
        => new ExportEncoderSettings(
            PngOptimizationLevel: (int)Math.Round(PngLevelSlider.Value),
            WebPLossless: WebPLosslessCheck.IsChecked == true,
            WebPEffort: (int)Math.Round(WebPEffortSlider.Value),
            AvifLossless: AvifLosslessCheck.IsChecked == true,
            AvifSpeed: (int)Math.Round(AvifSpeedSlider.Value),
            AvifChroma: AvifChromaCombo.SelectedIndex == 1 ? AvifChromaSubsampling.Yuv444 : AvifChromaSubsampling.Yuv420,
            JxlLossless: JxlLosslessCheck.IsChecked == true,
            JxlEffort: (int)Math.Round(JxlEffortSlider.Value)).Normalize();

    private void SettingsChanged(object sender, RoutedEventArgs e)
    {
        if (_loadingPreset)
            return;

        _hasPreview = false;
        _previewImage = null;
        _differenceMode = false;
        ApplyInspectionMode();
        SetStatus(Strings.ExportPreviewSettingsChanged, ExportPreviewStatus.Warning);

        CancelScoring();
        if (_scoringAvailable)
            ScoreText.Text = "";
        if (_qualityPreviewDelay is not null && ReferenceEquals(sender, QualitySlider))
        {
            _qualityPreviewDelay.Stop();
            _qualityPreviewDelay.Start();
        }
    }

    /// <summary>
    /// Scores the preview off the window's thread. A newer preview or a settings change cancels
    /// it, which ends both tools; the pair's files are deleted either way.
    /// </summary>
    internal async Task ScoreAsync(PerceptualScorePair? pair)
    {
        CancelScoring();
        if (pair is null)
            return;

        using (pair)
        {
            if (!_scoringAvailable || !pair.IsComplete)
                return;

            var cts = new CancellationTokenSource();
            _scoreCts = cts;
            ScoreText.Text = Strings.ExportPreviewScoresScoring;
            try
            {
                var scores = await Task.Run(() => PerceptualScoreService.Score(pair, cts.Token), cts.Token);
                if (!ReferenceEquals(_scoreCts, cts))
                    return;

                ScoreText.Text = FormatScores(scores);
                ScoreText.ToolTip = scores.Cropped
                    ? Strings.ExportPreviewScoresHint + Environment.NewLine + Strings.Format(nameof(Strings.ExportPreviewScoresCroppedHintFormat), PerceptualScoreService.CropSide)
                    : Strings.ExportPreviewScoresHint;
            }
            catch (OperationCanceledException)
            {
            }
            finally
            {
                if (ReferenceEquals(_scoreCts, cts))
                    _scoreCts = null;
                cts.Dispose();
            }
        }
    }

    internal static string FormatScores(PerceptualScores scores)
        => scores.Ssimulacra2 is null && scores.Butteraugli is null
            ? Strings.ExportPreviewScoresFailed
            : Strings.Format(
                nameof(Strings.ExportPreviewScoresFormat),
                scores.Ssimulacra2?.ToString("0.0", CultureInfo.CurrentCulture) ?? "-",
                scores.Butteraugli?.ToString("0.00", CultureInfo.CurrentCulture) ?? "-");

    private void CancelScoring()
    {
        _scoreCts?.Cancel();
        _scoreCts = null;
    }

    private void ApplyPreset(ExportPreviewPreset preset)
    {
        _loadingPreset = true;
        var request = ExportPreviewService.FromPreset(preset);
        ExtensionBox.Text = request.Extension;
        QualitySlider.Value = request.Quality;
        QualityText.Text = request.Quality.ToString(CultureInfo.InvariantCulture);
        MaxWidthBox.Text = request.MaxWidth.ToString(CultureInfo.InvariantCulture);
        MaxHeightBox.Text = request.MaxHeight.ToString(CultureInfo.InvariantCulture);
        ApplyEncoderSettings(ExportEncoderSettings.Default);
        UpdateEncoderControls(request.Extension);
        _loadingPreset = false;
        _hasPreview = false;
        _previewImage = null;
        _differenceMode = false;
        ApplyInspectionMode();
        SetStatus(Strings.ExportPreviewPresetReady, ExportPreviewStatus.Ready);
    }

    internal async Task BuildPreviewAsync()
    {
        if (!KeepUnderIsValid())
            return;

        using var previewOperation = BeginPreviewOperation();
        SetBusy(true);
        SetStatus(Strings.ExportPreviewEncoding, ExportPreviewStatus.Busy);
        try
        {
            var request = ReadRequest();
            var result = await Task.Run(
                () => _buildPreview(_source, _sourcePath, request, previewOperation.Token),
                previewOperation.Token);
            if (!IsCurrentPreview(previewOperation))
            {
                result.ScorePair?.Dispose();
                return;
            }

            _previewImage = result.PreviewImage;
            PreviewCanvas.Source = _previewImage;
            ApplySummary(result.Summary);
            _hasPreview = true;

            if (_differenceMode)
                BuildDifferenceImage();
            ApplyInspectionMode();

            SetStatus(Strings.ExportPreviewReady, ExportPreviewStatus.Ready);
            _ = ScoreAsync(result.ScorePair);
        }
        catch (OperationCanceledException) when (!IsCurrentPreview(previewOperation))
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException or ImageMagick.MagickException)
        {
            if (!IsCurrentPreview(previewOperation))
                return;

            _hasPreview = false;
            _previewImage = null;
            _differenceMode = false;
            ApplyInspectionMode();
            SetStatus(Strings.Format(nameof(Strings.ExportPreviewFailedFormat), ex.Message), ExportPreviewStatus.Error);
        }
        finally
        {
            if (IsCurrentPreview(previewOperation))
                SetBusy(false);
            CompletePreviewOperation(previewOperation);
        }
    }

    private ExportPreviewResult BuildPreviewCore(
        BitmapSource source,
        string? sourcePath,
        ExportPreviewRequest request,
        CancellationToken cancellationToken)
        => _previewService.BuildPreview(source, sourcePath, request, _original, cancellationToken);

    /// <summary>Says where the export is read from; only the original file has metadata to keep.</summary>
    private void ShowExportSource(bool fromOriginal)
    {
        KeepMetadataCheck.IsEnabled = fromOriginal;
        MetadataSourceText.Text = fromOriginal ? Strings.ExportPreviewFromOriginal : Strings.ExportPreviewFromScreen;
    }

    private PreviewOperation BeginPreviewOperation()
    {
        _previewCts?.Cancel();
        var cts = new CancellationTokenSource();
        var generation = unchecked(++_previewGeneration);
        _previewCts = cts;
        return new PreviewOperation(generation, cts);
    }

    private void CancelActivePreview()
    {
        unchecked
        {
            _previewGeneration++;
        }
        _previewCts?.Cancel();
    }

    private bool IsCurrentPreview(PreviewOperation previewOperation)
        => previewOperation.Generation == _previewGeneration && !previewOperation.Token.IsCancellationRequested;

    private void CompletePreviewOperation(PreviewOperation previewOperation)
    {
        if (ReferenceEquals(_previewCts, previewOperation.CancellationSource))
            _previewCts = null;
    }

    private void ExportCanvas_ViewChanged(object sender, EventArgs e)
    {
        if (_syncingCanvases || sender is not ZoomPanImage source || !source.IsVisible)
            return;

        _syncingCanvases = true;
        try
        {
            var state = source.GetViewState();
            if (!ReferenceEquals(source, OriginalCanvas) && OriginalCanvas.IsVisible)
                OriginalCanvas.SetViewState(state);
            if (!ReferenceEquals(source, PreviewCanvas) && PreviewCanvas.IsVisible)
                PreviewCanvas.SetViewState(state);
            if (!ReferenceEquals(source, DifferenceCanvas) && DifferenceCanvas.IsVisible)
                DifferenceCanvas.SetViewState(state);
        }
        finally
        {
            _syncingCanvases = false;
        }
    }

    private void DifferenceToggle_Click(object sender, RoutedEventArgs e)
    {
        if (!_hasPreview)
            return;

        _differenceMode = !_differenceMode;
        ApplyInspectionMode();

        if (_differenceMode)
            BuildDifferenceImage();
    }

    private void BuildDifferenceImage()
    {
        if (_previewImage is null)
            return;

        try
        {
            var diffBitmap = _previewService.BuildDifference(_source, _previewImage);
            DifferenceCanvas.Source = diffBitmap;
            DifferenceCanvas.SetViewState(PreviewCanvas.GetViewState());
        }
        catch
        {
            DifferenceCanvas.Source = null;
        }
    }

    private void WidenOriginalButton_Click(object sender, RoutedEventArgs e) => NudgeComparisonSplit(1);

    private void WidenPreviewButton_Click(object sender, RoutedEventArgs e) => NudgeComparisonSplit(-1);

    // Moves the comparison split a tenth of the way without dragging the divider.
    internal void NudgeComparisonSplit(int direction)
    {
        if (ComparisonSplitter.Parent is not Grid grid || grid.ColumnDefinitions.Count < 3)
            return;

        var left = grid.ColumnDefinitions[0];
        var right = grid.ColumnDefinitions[2];
        var share = NextComparisonShare(left.ActualWidth, right.ActualWidth, direction);
        left.Width = new GridLength(share, GridUnitType.Star);
        right.Width = new GridLength(1 - share, GridUnitType.Star);
    }

    internal static double NextComparisonShare(double leftWidth, double rightWidth, int direction)
    {
        var total = leftWidth + rightWidth;
        var share = total > 0 ? leftWidth / total : 0.5;
        return Math.Clamp(Math.Round((share + (0.1 * direction)) * 10) / 10, 0.2, 0.8);
    }

    private void ApplyInspectionMode()
    {
        if (!_differenceMode || !_hasPreview)
        {
            OriginalPane.Visibility = Visibility.Visible;
            PreviewPane.Visibility = Visibility.Visible;
            ComparisonSplitter.Visibility = Visibility.Visible;
            WidenOriginalButton.Visibility = Visibility.Visible;
            WidenPreviewButton.Visibility = Visibility.Visible;
            DifferencePane.Visibility = Visibility.Collapsed;
            DifferenceToggleText.Text = Strings.ExportPreviewDifference;
            return;
        }

        OriginalPane.Visibility = Visibility.Collapsed;
        PreviewPane.Visibility = Visibility.Collapsed;
        ComparisonSplitter.Visibility = Visibility.Collapsed;
        WidenOriginalButton.Visibility = Visibility.Collapsed;
        WidenPreviewButton.Visibility = Visibility.Collapsed;
        DifferencePane.Visibility = Visibility.Visible;
        DifferenceCanvas.SetViewState(PreviewCanvas.GetViewState());
        DifferenceToggleText.Text = Strings.ExportPreviewSideBySide;
    }

    /// <summary>False, with a note, when "Keep under" holds something that isn't a size.</summary>
    private bool KeepUnderIsValid()
    {
        if (ExportSizeLimit.TryParse(KeepUnderBox.Text, out _))
            return true;

        SetStatus(Strings.ExportPreviewKeepUnderInvalid, ExportPreviewStatus.Warning);
        return false;
    }

    private ExportPreviewRequest ReadRequest()
    {
        var request = ExportPreviewService.NormalizeRequest(new ExportPreviewRequest(
            ExtensionBox.Text,
            (int)Math.Round(QualitySlider.Value),
            Math.Max(0, ParseInt(MaxWidthBox.Text)),
            Math.Max(0, ParseInt(MaxHeightBox.Text)),
            KeepMetadata: KeepMetadataCheck.IsChecked != false,
            MaxBytes: ExportSizeLimit.TryParse(KeepUnderBox.Text, out var maxBytes) ? maxBytes : 0));

        if (!ExtensionBox.Text.Equals(request.Extension, StringComparison.OrdinalIgnoreCase))
            ExtensionBox.Text = request.Extension;

        return _activeEncoder is not null &&
               ExportEncoderRuntime.KindForExtension(request.Extension) == _activeEncoder.Pin.Kind
            ? request with { Encoder = ReadEncoderSettings() }
            : request;
    }

    private void ApplySummary(ExportPreviewSummary summary)
    {
        SourceSizeText.Text = summary.SourceSizeText;
        OutputSizeText.Text = summary.EstimatedSizeText;
        DeltaText.Text = summary.DeltaText;
        DimensionsText.Text = summary.DimensionsText;
        FormatText.Text = Strings.Format(nameof(Strings.ExportPreviewFormatQualityFormat), summary.FormatText, summary.QualityText);
        C2paStatusText.Text = summary.C2paHandoff.Summary;
        C2paDetailText.Text = summary.C2paHandoff.Detail;
        ShowExportSource(summary.FromOriginal);

        _warnings.Clear();
        foreach (var warning in summary.Warnings)
            _warnings.Add(warning);
        if (_warnings.Count == 0)
            _warnings.Add(Strings.ExportPreviewNoWarnings);
    }

    private void SetBusy(bool busy)
    {
        PreviewButton.IsEnabled = !busy;
        SaveCopyButton.IsEnabled = !busy;
        DifferenceToggle.IsEnabled = !busy;
        PresetCombo.IsEnabled = !busy;
        ExtensionBox.IsEnabled = !busy;
        QualitySlider.IsEnabled = !busy;
        MaxWidthBox.IsEnabled = !busy;
        MaxHeightBox.IsEnabled = !busy;
        EncoderControls.IsEnabled = !busy;
        BestOfButton.IsEnabled = !busy;
        BestOfTargetBox.IsEnabled = !busy;
    }

    private void SetStatus(string message, ExportPreviewStatus status)
    {
        StatusText.Text = message;
        StatusDot.ShowStatus(status switch
        {
            ExportPreviewStatus.Busy => "AccentBrush",
            ExportPreviewStatus.Warning => "YellowBrush",
            ExportPreviewStatus.Error => "RedBrush",
            _ => "GreenBrush"
        });
    }

    private static int ParseInt(string value)
        => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : 0;

    private static bool PathsReferToSameFile(string left, string right)
    {
        try
        {
            return string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
    }

    private enum ExportPreviewStatus
    {
        Ready,
        Busy,
        Warning,
        Error
    }

    private sealed class PreviewOperation : IDisposable
    {
        public PreviewOperation(int generation, CancellationTokenSource cancellationSource)
        {
            Generation = generation;
            CancellationSource = cancellationSource;
        }

        public int Generation { get; }

        public CancellationTokenSource CancellationSource { get; }

        public CancellationToken Token => CancellationSource.Token;

        public void Dispose()
            => CancellationSource.Dispose();
    }
}
