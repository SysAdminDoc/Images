using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Interop;
using Images.Localization;
using Images.Services;
using Microsoft.Win32;

namespace Images;

/// <summary>
/// One kind of Hugin job: its wording, the tools it needs and the work itself, which gets the
/// Hugin bin folder, the photos, a progress sink and a cancel token.
/// </summary>
public sealed record HuginJob(
    string Title,
    string Subtitle,
    string StartLabel,
    IReadOnlyList<string> Tools,
    Func<string, IReadOnlyList<string>, IProgress<HuginProgress>, CancellationToken, HuginRunResult> Run)
{
    /// <summary>V100-03: stitch the photos into a panorama saved beside the first one.</summary>
    public static HuginJob Panorama() => new(
        Strings.HuginPanoramaTitle,
        Strings.HuginPanoramaSubtitle,
        Strings.HuginStartPanorama,
        HuginRuntime.PanoramaTools,
        (bin, photos, progress, token) => HuginRuntime.StitchPanorama(
            bin, photos, HuginRuntime.OutputPathFor(photos[0], Strings.HuginPanoramaSuffix), progress, token));

    /// <summary>V100-04: merge a bracketed set into one 16-bit TIFF saved beside the first photo.</summary>
    public static HuginJob Fusion() => new(
        Strings.HuginFusionTitle,
        Strings.HuginFusionSubtitle,
        Strings.HuginStartFusion,
        HuginRuntime.FusionTools,
        (bin, photos, progress, token) => HuginRuntime.MergeExposures(
            bin, photos, HuginRuntime.OutputPathFor(photos[0], Strings.HuginFusionSuffix), progress, token));
}

/// <summary>
/// V100-03: runs a Hugin job on the chosen photos with step-by-step progress and Cancel, then
/// opens the picture it saved. Without Hugin it says where to get it.
/// </summary>
public partial class HuginWindow : Window
{
    private readonly HuginJob _job;
    private readonly IReadOnlyList<string> _photos;
    private readonly Action<string> _opened;
    private CancellationTokenSource? _running;
    private string? _binFolder;

    /// <param name="opened">Opens the saved picture in the viewer.</param>
    internal HuginWindow(HuginJob job, IReadOnlyList<string> photos, Action<string> opened)
    {
        _job = job;
        _photos = photos;
        _opened = opened;
        InitializeComponent();
        Title = job.Title;
        HeadingText.Text = job.Title;
        SubtitleText.Text = job.Subtitle;
        StartText.Text = job.StartLabel;
        AutomationProperties.SetName(StartButton, job.StartLabel);
        PhotoList.ItemsSource = photos.Select(Path.GetFileName).ToList();
        SourceInitialized += (_, _) => WindowChrome.ApplyDarkCaption(new WindowInteropHelper(this).Handle);
        Closing += (_, _) => _running?.Cancel();
        UseFolder(HuginRuntime.ResolveBinFolder(SettingsService.Instance.GetString(Keys.HuginFolder), job.Tools), Strings.Format(nameof(Strings.HuginNotFoundFormat), HuginRuntime.DownloadPage));
    }

    internal string? BinFolder => _binFolder;

    /// <summary>Takes <paramref name="folder"/> when it holds the job's tools; otherwise shows <paramref name="missing"/>.</summary>
    internal void UseFolder(string? folder, string missing)
    {
        _binFolder = HuginRuntime.HasTools(folder, _job.Tools) ? folder : null;
        FolderBox.Text = _binFolder ?? "";
        StatusText.Text = _binFolder is null ? missing : Strings.Format(nameof(Strings.HuginReadyFormat), _photos.Count);
        UpdateControls();
    }

    internal async Task StartAsync()
    {
        if (_binFolder is not { } folder || _running is not null)
            return;

        using var cts = new CancellationTokenSource();
        _running = cts;
        UpdateControls();
        StepProgress.Value = 0;
        StepProgress.Visibility = Visibility.Visible;
        var progress = new Progress<HuginProgress>(step =>
        {
            if (!ReferenceEquals(_running, cts))
                return;
            StepProgress.Value = (double)(step.Number - 1) / step.Count;
            StatusText.Text = Strings.Format(nameof(Strings.HuginStepFormat), step.Number, step.Count, step.Label);
        });
        try
        {
            var result = await Task.Run(() => _job.Run(folder, _photos, progress, cts.Token), cts.Token);
            StatusText.Text = result.Status switch
            {
                HuginRunStatus.Done => Strings.Format(nameof(Strings.HuginSavedFormat), Path.GetFileName(result.OutputPath))
                                       + (result.Message is { Length: > 0 } note ? " " + note : ""),
                HuginRunStatus.NoOverlap => Strings.HuginNoOverlap,
                HuginRunStatus.NotFound => Strings.Format(nameof(Strings.HuginNotFoundFormat), HuginRuntime.DownloadPage),
                HuginRunStatus.TimedOut => Strings.Format(nameof(Strings.HuginTimedOutFormat), result.Message ?? ""),
                _ => Strings.Format(nameof(Strings.HuginFailedFormat), result.Message ?? "")
            };
            if (result is { Status: HuginRunStatus.Done, OutputPath: { } saved })
            {
                StepProgress.Value = 1;
                _opened(saved);
            }
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = Strings.HuginCanceled;
        }
        finally
        {
            _running = null;
            StepProgress.Visibility = Visibility.Collapsed;
            UpdateControls();
        }
    }

    private void ChooseFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = Strings.HuginChooseFolderTitle };
        if (Directory.Exists(FolderBox.Text))
            dialog.InitialDirectory = FolderBox.Text;
        if (dialog.ShowDialog(this) != true)
            return;
        if (HuginRuntime.HasTools(dialog.FolderName, _job.Tools))
            SettingsService.Instance.SetString(Keys.HuginFolder, dialog.FolderName);
        UseFolder(dialog.FolderName, Strings.HuginFolderMissingTools);
    }

    private async void StartButton_Click(object sender, RoutedEventArgs e) => await StartAsync();

    // Cancel stops a running job; with nothing running it closes the window.
    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        if (_running is not null)
            _running.Cancel();
        else
            Close();
    }

    private void UpdateControls()
    {
        var idle = _running is null;
        ChooseFolderButton.IsEnabled = idle;
        StartButton.IsEnabled = idle && _binFolder is not null && _photos.Count >= 2;
    }
}
