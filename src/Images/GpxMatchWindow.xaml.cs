using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using System.Xml;
using Images.Localization;
using Images.Services;

namespace Images;

public sealed record GpxMatchRow(string Photo, string Time, string Position, string Distance, string Note);

/// <summary>
/// V40-33: matches a folder or selection to a GPX track. Every photo is listed with its time,
/// the position it would get and how far that is from a real track point before anything is
/// written; photos that don't match are listed with the reason and left alone.
/// </summary>
public partial class GpxMatchWindow : Window
{
    private readonly IReadOnlyList<string> _photos;
    private readonly Func<IReadOnlyList<GpxMatch>, Task<bool>> _apply;
    private readonly ConcurrentDictionary<string, (DateTimeOffset? Captured, bool HasLocation)> _facts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Func<string, (DateTimeOffset? Captured, bool HasLocation)> _readFacts;
    private readonly DispatcherTimer _previewDelay;
    private GpxTrack? _track;
    private IReadOnlyList<GpxMatch> _matches = [];
    private int _previewGeneration;
    private bool _writing;

    /// <param name="apply">Writes the matched positions; returns true when the window can close.</param>
    internal GpxMatchWindow(
        IReadOnlyList<string> photos,
        Func<IReadOnlyList<GpxMatch>, Task<bool>> apply,
        Func<string, (DateTimeOffset? Captured, bool HasLocation)>? readFacts = null)
    {
        _photos = photos;
        _apply = apply;
        _readFacts = readFacts ?? GpxMatchService.ReadFacts;
        InitializeComponent();

        SubtitleText.Text = Strings.Format(nameof(Strings.GpxMatchSubtitleFormat), photos.Count, photos.Count == 1 ? "" : "s");
        StatusText.Text = Strings.GpxMatchNoTrack;

        _previewDelay = new DispatcherTimer(TimeSpan.FromMilliseconds(250), DispatcherPriority.Background, async (_, _) =>
        {
            _previewDelay!.Stop();
            await RefreshPreviewAsync();
        }, Dispatcher);
        _previewDelay.Stop();

        SourceInitialized += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            WindowChrome.ApplyDarkCaption(hwnd);
        };
    }

    internal IReadOnlyList<GpxMatch> Matches => _matches;

    internal string OffsetText
    {
        get => OffsetBox.Text;
        set => OffsetBox.Text = value;
    }

    private void BrowseButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Strings.GpxMatchTrack,
            Filter = Strings.GpxMatchFileFilter,
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) == true)
            _ = LoadTrackAsync(dialog.FileName);
    }

    /// <summary>Reads the track off the window's thread, then lists the matches.</summary>
    internal async Task LoadTrackAsync(string path)
    {
        TrackBox.Text = path;
        ApplyButton.IsEnabled = false;
        SetStatus(Strings.GpxMatchReading);
        try
        {
            _track = await Task.Run(() => GpxMatchService.LoadTrack(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or XmlException)
        {
            _track = null;
            _matches = [];
            PreviewList.ItemsSource = null;
            SetStatus(Strings.Format(nameof(Strings.GpxMatchFailedFormat), ex.Message));
            return;
        }

        await RefreshPreviewAsync();
    }

    private void Settings_Changed(object sender, RoutedEventArgs e)
    {
        if (_previewDelay is null || !IsLoaded || _track is null)
            return;
        ApplyButton.IsEnabled = false;
        _previewDelay.Stop();
        _previewDelay.Start();
    }

    /// <summary>Matches every photo off the window's thread, then lists them.</summary>
    internal async Task RefreshPreviewAsync()
    {
        var track = _track;
        if (track is null)
            return;

        // Counted before the boxes are checked, so a preview still running for the old values
        // can't land after an invalid one and switch Apply back on.
        var generation = ++_previewGeneration;
        if (!GpxMatchService.TryParseOffset(OffsetBox.Text, out var offset))
        {
            ApplyButton.IsEnabled = false;
            SetStatus(Strings.GpxMatchInvalidOffset);
            return;
        }

        if (!int.TryParse(MaxGapBox.Text.Trim(), NumberStyles.None, CultureInfo.CurrentCulture, out var gapMinutes) ||
            gapMinutes is < 1 or > 1440)
        {
            ApplyButton.IsEnabled = false;
            SetStatus(Strings.GpxMatchInvalidGap);
            return;
        }

        var replace = ReplaceExistingBox.IsChecked == true;
        SetStatus(Strings.GpxMatchReading);
        var matches = await Task.Run(() => GpxMatchService.Preview(
            track,
            _photos,
            offset,
            TimeSpan.FromMinutes(gapMinutes),
            replace,
            path => _facts.GetOrAdd(path, _readFacts)));
        if (generation != _previewGeneration)
            return;

        _matches = matches;
        var metric = RegionInfo.CurrentRegion.IsMetric;
        PreviewList.ItemsSource = matches.Select(match => ToRow(match, metric)).ToList();
        var matched = matches.Count(match => match.Status == GpxMatchStatus.Matched);
        ApplyButton.IsEnabled = matched > 0 && !_writing;
        SetStatus(Strings.Format(
            nameof(Strings.GpxMatchReadyFormat),
            matched,
            matches.Count,
            track.Start.ToLocalTime().ToString("g", CultureInfo.CurrentCulture),
            track.End.ToLocalTime().ToString("g", CultureInfo.CurrentCulture)));
    }

    internal static GpxMatchRow ToRow(GpxMatch match, bool metric)
        => new(
            Path.GetFileName(match.Path),
            match.Time?.ToLocalTime().ToString("G", CultureInfo.CurrentCulture) ?? "",
            match is { Latitude: { } lat, Longitude: { } lon }
                ? string.Create(CultureInfo.InvariantCulture, $"{lat:F5}, {lon:F5}")
                : "",
            match.DistanceMeters is { } meters ? GpxMatchService.FormatDistance(meters, metric) : "",
            match.Status switch
            {
                GpxMatchStatus.OutsideTrack => Strings.GpxMatchNoteOutside,
                GpxMatchStatus.InGap => Strings.GpxMatchNoteGap,
                GpxMatchStatus.NoCaptureTime => Strings.GpxMatchNoteNoTime,
                GpxMatchStatus.HasLocation => Strings.GpxMatchNoteHasLocation,
                _ => "",
            });

    private async void ApplyButton_Click(object sender, RoutedEventArgs e) => await ApplyAsync();

    /// <summary>Writes the matched positions, then closes the window.</summary>
    internal async Task<bool> ApplyAsync()
    {
        if (_writing || !_matches.Any(match => match.Status == GpxMatchStatus.Matched))
            return false;

        _writing = true;
        ApplyButton.IsEnabled = false;
        Workspace.IsEnabled = false;
        SetStatus(Strings.GpxMatchWriting);
        var done = await _apply(_matches);
        if (done)
        {
            Close();
            return true;
        }

        _writing = false;
        Workspace.IsEnabled = true;
        await RefreshPreviewAsync();
        return false;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void SetStatus(string text) => StatusText.Text = text;
}
