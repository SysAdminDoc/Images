using System.Collections.Concurrent;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using Images.Localization;
using Images.Services;

namespace Images;

public sealed record ShiftCaptureTimeListRow(string Photo, string Before, string After, string Note);

/// <summary>
/// V140-189: moves the capture time of a selection or folder by the same amount. Every photo is
/// listed with its time now and after the shift before anything is written; photos with no
/// capture date, or whose new date would make no sense, are listed as skipped and left alone.
/// </summary>
public partial class ShiftCaptureTimeWindow : Window
{
    private readonly IReadOnlyList<string> _photos;
    private readonly Func<IReadOnlyList<CaptureTimeShiftRow>, TimeSpan, Task<bool>> _apply;
    private readonly Func<string, string?> _readCaptureDate;
    private readonly ConcurrentDictionary<string, string?> _dates = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _previewDelay;
    private IReadOnlyList<CaptureTimeShiftRow> _rows = [];
    private TimeSpan _shift;
    private int _previewGeneration;
    private bool _writing;

    /// <param name="apply">Writes the shifted rows; returns true when the window can close.</param>
    internal ShiftCaptureTimeWindow(
        IReadOnlyList<string> photos,
        Func<IReadOnlyList<CaptureTimeShiftRow>, TimeSpan, Task<bool>> apply,
        Func<string, string?>? readCaptureDate = null)
    {
        _photos = photos;
        _apply = apply;
        _readCaptureDate = readCaptureDate ?? CaptureTimeShift.ReadCaptureDate;
        InitializeComponent();

        SubtitleText.Text = Strings.Format(nameof(Strings.ShiftCaptureTimeSubtitleFormat), photos.Count, photos.Count == 1 ? "" : "s");
        _previewDelay = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, async (_, _) =>
        {
            _previewDelay!.Stop();
            await RefreshPreviewAsync();
        }, Dispatcher);
        _previewDelay.Stop();

        Loaded += async (_, _) => await RefreshPreviewAsync();
        SourceInitialized += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            WindowChrome.ApplyDarkCaption(hwnd);
        };
    }

    internal IReadOnlyList<CaptureTimeShiftRow> Rows => _rows;

    internal string ShiftText
    {
        get => ShiftBox.Text;
        set => ShiftBox.Text = value;
    }

    private void ShiftBox_TextChanged(object sender, RoutedEventArgs e)
    {
        if (_previewDelay is null || !IsLoaded)
            return;
        ApplyButton.IsEnabled = false;
        _previewDelay.Stop();
        _previewDelay.Start();
    }

    /// <summary>Reads each photo's capture date off the window's thread once, then lists the shift.</summary>
    internal async Task RefreshPreviewAsync()
    {
        var generation = ++_previewGeneration;
        if (!CaptureTimeShift.TryParse(ShiftBox.Text, out var shift))
        {
            ApplyButton.IsEnabled = false;
            StatusText.Text = Strings.ShiftCaptureTimeInvalid;
            return;
        }

        StatusText.Text = Strings.ShiftCaptureTimeReading;
        var rows = await Task.Run(() => CaptureTimeShift.Plan(_photos, shift, path => _dates.GetOrAdd(path, _readCaptureDate)));
        if (generation != _previewGeneration)
            return;

        _rows = rows;
        _shift = shift;
        PreviewList.ItemsSource = rows.Select(ToRow).ToList();
        var shifted = rows.Count(row => row.Status == CaptureTimeShiftStatus.Shifted);
        ApplyButton.IsEnabled = shifted > 0 && !_writing;
        StatusText.Text = Strings.Format(nameof(Strings.ShiftCaptureTimeReadyFormat), shifted, rows.Count, rows.Count - shifted);
    }

    internal static ShiftCaptureTimeListRow ToRow(CaptureTimeShiftRow row)
        => new(
            Path.GetFileName(row.Path),
            row.Before is null ? "" : MetadataFields.Display(MetadataField.CaptureDate, row.Before),
            row.After is null ? "" : MetadataFields.Display(MetadataField.CaptureDate, row.After),
            row.Status switch
            {
                CaptureTimeShiftStatus.NoCaptureDate => Strings.ShiftCaptureTimeNoteNoDate,
                CaptureTimeShiftStatus.OutOfRange => Strings.ShiftCaptureTimeNoteOutOfRange,
                _ => "",
            });

    private async void ApplyButton_Click(object sender, RoutedEventArgs e) => await ApplyAsync();

    /// <summary>Writes the shift, then closes the window.</summary>
    internal async Task<bool> ApplyAsync()
    {
        if (_writing || !_rows.Any(row => row.Status == CaptureTimeShiftStatus.Shifted))
            return false;

        _writing = true;
        ApplyButton.IsEnabled = false;
        Workspace.IsEnabled = false;
        StatusText.Text = Strings.ShiftCaptureTimeWriting;
        var done = await _apply(_rows, _shift);
        if (done)
        {
            Close();
            return true;
        }

        _writing = false;
        Workspace.IsEnabled = true;
        _dates.Clear();
        await RefreshPreviewAsync();
        return false;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
}
