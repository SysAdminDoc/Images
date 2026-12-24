using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Images.Localization;
using Images.Services;

namespace Images;

public partial class AdjustmentsWindow : Window
{
    private const int PreviewEdge = 820;

    private readonly string _imagePath;
    private readonly Action<ImageAdjustmentPlan> _apply;
    private readonly Action<RawDevelopPlan>? _applyDevelop;
    private readonly RawDevelopPlan _initialDevelop;
    private readonly DispatcherTimer _previewTimer;
    private int _previewVersion;
    private bool _isReady;

    /// <param name="develop">The RAW's develop step today, or null when it has none.</param>
    /// <param name="applyDevelop">Saves a changed develop step. The develop controls show only
    /// when this is given and the file is a camera RAW.</param>
    public AdjustmentsWindow(
        string imagePath,
        Action<ImageAdjustmentPlan> apply,
        RawDevelopPlan? develop = null,
        Action<RawDevelopPlan>? applyDevelop = null)
    {
        _imagePath = imagePath;
        _apply = apply;
        _applyDevelop = RawDevelopService.CanDevelop(imagePath) ? applyDevelop : null;
        _initialDevelop = ImageAdjustmentService.Normalize(develop ?? RawDevelopPlan.Default);
        _previewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(160) };
        _previewTimer.Tick += PreviewTimer_Tick;

        InitializeComponent();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            WindowChrome.ApplyDarkCaption(hwnd);
        };

        Closed += (_, _) => _previewTimer.Stop();

        DevelopPanel.Visibility = _applyDevelop is null ? Visibility.Collapsed : Visibility.Visible;
        ResetSliders();
        SetDevelop(_initialDevelop);
        _isReady = true;
        SchedulePreview(immediate: true);
    }

    private void AdjustmentSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_isReady)
            return;

        UpdateText();
        SchedulePreview();
    }

    private void DevelopWhiteBalance_Changed(object sender, RoutedEventArgs e)
    {
        if (_isReady)
            SchedulePreview();
    }

    private void PreviewTimer_Tick(object? sender, EventArgs e)
    {
        _previewTimer.Stop();
        _ = RefreshPreviewAsync();
    }

    private async Task RefreshPreviewAsync()
    {
        var plan = CurrentPlan();
        var develop = CurrentDevelop();
        var version = ++_previewVersion;
        ApplyButton.IsEnabled = !plan.IsIdentity || IsChanged(develop);
        SummaryText.Text = Summary(plan, develop);

        if (!File.Exists(_imagePath))
        {
            StatusText.Text = Strings.AdjustmentsPreviewUnavailableMissingFile;
            PreviewImage.Source = null;
            return;
        }

        try
        {
            StatusText.Text = Strings.AdjustmentsUpdatingPreview;
            var preview = await Task.Run(() => develop is null
                ? ImageAdjustmentService.CreatePreview(_imagePath, plan, PreviewEdge)
                : DevelopedPreview(_imagePath, develop, plan));
            if (version != _previewVersion)
                return;

            PreviewImage.Source = preview;
            StatusText.Text = plan.IsIdentity && !IsChanged(develop)
                ? Strings.AdjustmentsMoveSliderToPreview
                : Strings.AdjustmentsPreviewReadyEnter;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or NotSupportedException or ImageMagick.MagickException)
        {
            if (version != _previewVersion)
                return;

            PreviewImage.Source = null;
            StatusText.Text = Strings.Format("AdjustmentsPreviewFailedFormat", ex.Message);
        }
    }

    private void ApplyButton_Click(object sender, RoutedEventArgs e) => ApplyAndClose();

    private void ResetButton_Click(object sender, RoutedEventArgs e)
    {
        ResetSliders();
        SetDevelop(RawDevelopPlan.Default);
        SchedulePreview();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            ApplyAndClose();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
    }

    private void ApplyAndClose()
    {
        var plan = CurrentPlan();
        var develop = CurrentDevelop();
        if (plan.IsIdentity && !IsChanged(develop))
        {
            StatusText.Text = Strings.AdjustmentsMoveSliderBeforeApplying;
            return;
        }

        // The develop step is saved first: it comes first in the edit stack.
        if (develop is not null && IsChanged(develop))
            _applyDevelop?.Invoke(develop);
        if (!plan.IsIdentity)
            _apply(plan);
        Close();
    }

    private void SchedulePreview(bool immediate = false)
    {
        _previewTimer.Stop();
        if (immediate)
        {
            _ = RefreshPreviewAsync();
            return;
        }

        _previewVersion++;
        StatusText.Text = Strings.AdjustmentsPreviewQueued;
        _previewTimer.Start();
    }

    private void ResetSliders()
    {
        var plan = ImageAdjustmentPlan.Default;
        BlackPointSlider.Value = plan.BlackPoint;
        WhitePointSlider.Value = plan.WhitePoint;
        GammaSlider.Value = plan.Gamma;
        CurveSlider.Value = plan.Curve;
        HueSlider.Value = plan.Hue;
        SaturationSlider.Value = plan.Saturation;
        LightnessSlider.Value = plan.Lightness;
        UpdateText();
    }

    private ImageAdjustmentPlan CurrentPlan()
        => ImageAdjustmentService.Normalize(new ImageAdjustmentPlan(
            BlackPointSlider.Value,
            WhitePointSlider.Value,
            GammaSlider.Value,
            CurveSlider.Value,
            HueSlider.Value,
            SaturationSlider.Value,
            LightnessSlider.Value));

    private void SetDevelop(RawDevelopPlan plan)
    {
        AutoWhiteBalanceCheckBox.IsChecked = plan.WhiteBalance == RawWhiteBalance.Auto;
        TemperatureSlider.Value = plan.Temperature;
        TintSlider.Value = plan.Tint;
        ExposureSlider.Value = plan.Exposure;
        HighlightsSlider.Value = plan.Highlights;
        ShadowsSlider.Value = plan.Shadows;
        CurveDarksSlider.Value = plan.CurveDarks;
        CurveMidtonesSlider.Value = plan.CurveMidtones;
        CurveLightsSlider.Value = plan.CurveLights;
        UpdateText();
    }

    private RawDevelopPlan? CurrentDevelop()
        => _applyDevelop is null
            ? null
            : ImageAdjustmentService.Normalize(new RawDevelopPlan(
                AutoWhiteBalanceCheckBox.IsChecked == true ? RawWhiteBalance.Auto : RawWhiteBalance.AsShot,
                TemperatureSlider.Value,
                TintSlider.Value,
                ExposureSlider.Value,
                HighlightsSlider.Value,
                ShadowsSlider.Value,
                CurveDarksSlider.Value,
                CurveMidtonesSlider.Value,
                CurveLightsSlider.Value));

    private bool IsChanged(RawDevelopPlan? develop) => develop is not null && develop != _initialDevelop;

    // The develop step comes first in the edit stack, so the adjustment is previewed on top of it.
    private static BitmapSource DevelopedPreview(string path, RawDevelopPlan develop, ImageAdjustmentPlan plan)
    {
        var developed = RawDevelopService.RenderPreview(path, develop, PreviewEdge);
        return plan.IsIdentity
            ? developed
            : ImageExportService.RenderPreview(
                developed,
                [new EditOperation("preview", "adjust", DateTimeOffset.UtcNow, true, plan.ToEditParameters())]);
    }

    private static string Summary(ImageAdjustmentPlan plan, RawDevelopPlan? develop)
    {
        var parts = new List<string>(2);
        if (develop is { IsIdentity: false })
            parts.Add(develop.Label);
        if (!plan.IsIdentity)
            parts.Add(plan.Summary);
        return parts.Count == 0 ? Strings.AdjustmentsNoAdjustmentActive : string.Join(Environment.NewLine, parts);
    }

    private void UpdateText()
    {
        BlackPointText.Text = Percent(BlackPointSlider.Value);
        WhitePointText.Text = Percent(WhitePointSlider.Value);
        GammaText.Text = GammaSlider.Value.ToString("0.00", CultureInfo.InvariantCulture);
        CurveText.Text = Signed(CurveSlider.Value);
        HueText.Text = Signed(HueSlider.Value) + Strings.AdjustmentsDegreeSuffix;
        SaturationText.Text = Percent(SaturationSlider.Value);
        LightnessText.Text = Percent(LightnessSlider.Value);
        TemperatureText.Text = Signed(TemperatureSlider.Value);
        TintText.Text = Signed(TintSlider.Value);
        ExposureText.Text = ExposureSlider.Value.ToString("+0.0#;-0.0#;0", CultureInfo.InvariantCulture) + Strings.AdjustmentsExposureSuffix;
        HighlightsText.Text = Signed(HighlightsSlider.Value);
        ShadowsText.Text = Signed(ShadowsSlider.Value);
        CurveDarksText.Text = Signed(CurveDarksSlider.Value);
        CurveMidtonesText.Text = Signed(CurveMidtonesSlider.Value);
        CurveLightsText.Text = Signed(CurveLightsSlider.Value);
    }

    private static string Percent(double value)
        => value.ToString("0.#", CultureInfo.InvariantCulture) + "%";

    private static string Signed(double value)
        => value.ToString("+0.#;-0.#;0", CultureInfo.InvariantCulture);
}
