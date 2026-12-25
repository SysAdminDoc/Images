using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Images.Localization;
using Images.Services;
using Microsoft.Win32;

namespace Images;

/// <summary>A G'MIC preview: the picture it made (null when it failed) and how the run went.</summary>
public sealed record GmicPreview(BitmapSource? Image, GmicRunResult Result);

/// <summary>One slider row; changing its value asks the window for a new preview.</summary>
public sealed class GmicParameterRow(GmicParameter parameter, Action changed) : INotifyPropertyChanged
{
    private double _value = parameter.Default;

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Label => parameter.Label;
    public double Minimum => parameter.Minimum;
    public double Maximum => parameter.Maximum;
    public double Step => parameter.Step;
    public string ValueText => parameter.Format(_value);

    public double Value
    {
        get => _value;
        set
        {
            var clamped = Math.Clamp(value, parameter.Minimum, parameter.Maximum);
            if (clamped.Equals(_value))
                return;
            _value = clamped;
            OnPropertyChanged();
            OnPropertyChanged(nameof(ValueText));
            changed();
        }
    }

    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>
/// V70-02: the curated G'MIC filters. A preview runs on a smaller copy of the picture a moment
/// after the filter or a slider changes; Apply runs it on the full picture off the window's
/// thread and puts the result on the edit stack. Cancel ends G'MIC.
/// </summary>
public partial class GmicFiltersWindow : Window
{
    private readonly Func<GmicFilter, double[], CancellationToken, Task<GmicPreview>> _preview;
    private readonly Func<GmicFilter, double[], CancellationToken, Task<GmicRunResult>> _apply;
    private readonly Func<string, CancellationToken, Task<string?>> _probe;
    private readonly DispatcherTimer _previewDelay;
    private readonly CancellationTokenSource _closing = new();
    private CancellationTokenSource? _previewing;
    private CancellationTokenSource? _running;
    private bool _ready;
    private int _checkGeneration;

    /// <param name="preview">Runs the filter on a smaller copy of the open picture.</param>
    /// <param name="apply">Runs the filter on the open picture and adds the result to its edit stack.</param>
    /// <param name="probe">The G'MIC version a program reports, or null when it isn't G'MIC.</param>
    internal GmicFiltersWindow(
        Func<GmicFilter, double[], CancellationToken, Task<GmicPreview>> preview,
        Func<GmicFilter, double[], CancellationToken, Task<GmicRunResult>> apply,
        Func<string, CancellationToken, Task<string?>>? probe = null)
    {
        _preview = preview;
        _apply = apply;
        _probe = probe ?? ((path, token) => Task.Run(() => GmicRuntime.ProbeVersion(path, token), token));
        InitializeComponent();
        _previewDelay = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(350) };
        _previewDelay.Tick += async (_, _) =>
        {
            _previewDelay.Stop();
            await PreviewAsync();
        };
        FilterList.ItemsSource = GmicRuntime.Filters;
        SourceInitialized += (_, _) => WindowChrome.ApplyDarkCaption(new WindowInteropHelper(this).Handle);
        Loaded += async (_, _) => await CheckProgramAsync(SettingsService.Instance.GetString(Keys.GmicPath));
        Closing += (_, _) =>
        {
            _previewDelay.Stop();
            _closing.Cancel();
            _previewing?.Cancel();
            _running?.Cancel();
        };
    }

    internal GmicFilter? SelectedFilter => FilterList.SelectedItem as GmicFilter;

    internal double[] CurrentValues
        => ParameterList.ItemsSource is IEnumerable<GmicParameterRow> rows ? rows.Select(row => row.Value).ToArray() : [];

    /// <summary>Checks the picked program and, when it is G'MIC, opens the filter list.</summary>
    internal async Task CheckProgramAsync(string? path)
    {
        var generation = ++_checkGeneration;
        _ready = false;
        UpdateControls();
        VersionText.Text = "";
        if (string.IsNullOrWhiteSpace(path))
        {
            ProgramBox.Text = "";
            StatusText.Text = Strings.GmicNoProgram;
            return;
        }

        ProgramBox.Text = path;
        StatusText.Text = Strings.GmicChecking;
        var version = await _probe(path, _closing.Token);
        if (generation != _checkGeneration || _closing.IsCancellationRequested)
            return;
        if (version is null)
        {
            StatusText.Text = Strings.GmicNotGmic;
            return;
        }

        VersionText.Text = string.Equals(version, GmicRuntime.TestedVersion, StringComparison.Ordinal)
            ? Strings.Format(nameof(Strings.GmicVersionFormat), version)
            : Strings.Format(nameof(Strings.GmicVersionUntestedFormat), version, GmicRuntime.TestedVersion);
        StatusText.Text = "";
        _ready = true;
        UpdateControls();
        if (FilterList.SelectedItem is null)
            FilterList.SelectedIndex = 0;
        else
            SchedulePreview();
    }

    /// <summary>Runs the preview now for the chosen filter and values; a newer one supersedes it.</summary>
    internal async Task PreviewAsync()
    {
        if (!_ready || _running is not null || SelectedFilter is not { } filter)
            return;

        _previewing?.Cancel();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        _previewing = cts;
        StatusText.Text = Strings.GmicPreviewing;
        try
        {
            var preview = await _preview(filter, CurrentValues, cts.Token);
            if (!ReferenceEquals(_previewing, cts) || cts.IsCancellationRequested)
                return;
            if (preview.Image is not null)
                PreviewImage.Source = preview.Image;
            StatusText.Text = preview.Result.Status == GmicRunStatus.Done
                ? Strings.Format(nameof(Strings.GmicPreviewReadyFormat), filter.Title)
                : Strings.Format(nameof(Strings.GmicPreviewFailedFormat), Describe(preview.Result));
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            if (ReferenceEquals(_previewing, cts))
                _previewing = null;
        }
    }

    internal async Task ApplyAsync()
    {
        if (!_ready || _running is not null || SelectedFilter is not { } filter)
            return;

        _previewDelay.Stop();
        _previewing?.Cancel();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(_closing.Token);
        _running = cts;
        UpdateControls();
        StatusText.Text = Strings.Format(nameof(Strings.GmicRunningFormat), filter.Title);
        try
        {
            var result = await _apply(filter, CurrentValues, cts.Token);
            StatusText.Text = result.Status switch
            {
                GmicRunStatus.Done => Strings.Format(nameof(Strings.GmicAppliedFormat), filter.Title),
                GmicRunStatus.TimedOut => Strings.GmicTimedOut,
                _ => Strings.Format(nameof(Strings.GmicFailedFormat), filter.Title, Describe(result))
            };
        }
        catch (OperationCanceledException)
        {
            if (!_closing.IsCancellationRequested)
                StatusText.Text = Strings.GmicCanceled;
        }
        finally
        {
            _running = null;
            if (!_closing.IsCancellationRequested)
                UpdateControls();
        }
    }

    private static string Describe(GmicRunResult result) => result.Status switch
    {
        GmicRunStatus.NotSet => Strings.GmicNoProgram,
        GmicRunStatus.NotGmic => Strings.GmicNotGmic,
        GmicRunStatus.TimedOut => Strings.GmicTimedOut,
        _ => result.Message ?? ""
    };

    private void SchedulePreview()
    {
        if (!_ready || _running is not null)
            return;
        _previewDelay.Stop();
        _previewDelay.Start();
    }

    private async void ChooseProgramButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = Strings.GmicChooseProgramTitle,
            Filter = "gmic.exe|gmic.exe|*.exe|*.exe",
            CheckFileExists = true,
        };
        if (File.Exists(ProgramBox.Text))
            dialog.InitialDirectory = Path.GetDirectoryName(ProgramBox.Text);
        if (dialog.ShowDialog(this) != true)
            return;
        SettingsService.Instance.SetString(Keys.GmicPath, dialog.FileName);
        await CheckProgramAsync(dialog.FileName);
    }

    private void FilterList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SelectedFilter is not { } filter)
        {
            ParameterList.ItemsSource = null;
            return;
        }

        ParameterList.ItemsSource = filter.Parameters.Select(parameter => new GmicParameterRow(parameter, SchedulePreview)).ToList();
        NoSettingsText.Visibility = filter.Parameters.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateControls();
        SchedulePreview();
    }

    private async void ApplyButton_Click(object sender, RoutedEventArgs e) => await ApplyAsync();

    // Cancel ends a running filter; with nothing running it closes the window.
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
        ChooseProgramButton.IsEnabled = idle;
        FilterList.IsEnabled = _ready && idle;
        ParameterList.IsEnabled = _ready && idle;
        ApplyButton.IsEnabled = _ready && idle && SelectedFilter is not null;
    }
}
