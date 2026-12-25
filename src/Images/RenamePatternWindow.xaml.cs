using System.Collections.Concurrent;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Images.Localization;
using Images.Services;

namespace Images;

public sealed record RenamePreviewRow(string OldName, string NewName, string Note);

/// <summary>
/// Renames a selection of photos, or a whole folder, from a pattern. Every new name is shown before
/// anything changes, and the run is one undo step.
/// </summary>
public partial class RenamePatternWindow : Window
{
    private readonly IReadOnlyList<string> _photos;
    private readonly RenameService _renames;
    private readonly ConcurrentDictionary<string, RenameFacts> _facts = new(StringComparer.OrdinalIgnoreCase);
    private readonly DispatcherTimer _previewDelay;
    private IReadOnlyList<BatchRenameRow> _plan = [];
    private int _previewGeneration;
    private bool _renaming;

    /// <summary>Raised on the window's thread after a run, with its undo entry.</summary>
    public event EventHandler<RenameService.UndoEntry>? Renamed;

    internal RenamePatternWindow(IReadOnlyList<string> photos, RenameService renames)
    {
        _photos = photos;
        _renames = renames;
        InitializeComponent();

        SubtitleText.Text = Strings.Format(nameof(Strings.RenamePatternSubtitleFormat), photos.Count, photos.Count == 1 ? "" : "s");
        foreach (var token in RenamePattern.Tokens)
        {
            var button = new Button
            {
                Content = token,
                Style = (Style)FindResource("ChromeButton"),
                Margin = new Thickness(0, 0, 6, 6),
            };
            System.Windows.Automation.AutomationProperties.SetName(button, Strings.Format(nameof(Strings.RenamePatternInsertTokenFormat), token));
            button.Click += (_, _) => InsertToken(token);
            TokenButtons.Children.Add(button);
        }

        foreach (var digits in Enumerable.Range(1, 6))
            CounterDigitsCombo.Items.Add(digits);
        CounterDigitsCombo.SelectedItem = 3;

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
        Loaded += async (_, _) => await RefreshPreviewAsync();
    }

    internal IReadOnlyList<BatchRenameRow> Plan => _plan;

    internal string Pattern
    {
        get => PatternBox.Text;
        set => PatternBox.Text = value;
    }

    internal void InsertToken(string token)
    {
        var caret = PatternBox.CaretIndex;
        PatternBox.SelectedText = token;
        PatternBox.CaretIndex = caret + token.Length;
        PatternBox.Focus();
    }

    private void PatternBox_TextChanged(object sender, TextChangedEventArgs e) => QueuePreview();

    private void CounterDigitsCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => QueuePreview();

    private void QueuePreview()
    {
        if (_previewDelay is null || !IsLoaded)
            return;
        RenameButton.IsEnabled = false;
        _previewDelay.Stop();
        _previewDelay.Start();
    }

    /// <summary>Works out the new names off the window's thread, then lists them.</summary>
    internal async Task RefreshPreviewAsync()
    {
        var generation = ++_previewGeneration;
        var pattern = PatternBox.Text;
        var counter = new RenameCounter(
            int.TryParse(CounterStartBox.Text, out var start) ? start : 1,
            CounterDigitsCombo.SelectedItem is int digits ? digits : 3);
        SetStatus(Strings.RenamePatternReading);

        IReadOnlyList<BatchRenameRow> plan;
        try
        {
            plan = await Task.Run(() => BatchRenamePlanner.Plan(_photos, pattern, counter, path => _facts.GetOrAdd(path, RenamePattern.ReadFacts)));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException or NotSupportedException or ImageMagick.MagickException)
        {
            SetStatus(Strings.Format(nameof(Strings.RenamePatternFailedFormat), ex.Message));
            return;
        }

        if (generation != _previewGeneration || !IsLoaded)
            return;

        _plan = plan;
        PreviewList.ItemsSource = plan.Select(row => new RenamePreviewRow(row.OldName, row.NewName, Note(row))).ToList();
        var changing = plan.Count(row => row.Changed);
        var collisions = plan.Count(row => row.Collision);
        RenameButton.IsEnabled = changing > 0 && !_renaming;
        SetStatus(collisions > 0
            ? Strings.Format(nameof(Strings.RenamePatternReadyWithCollisionsFormat), changing, collisions)
            : Strings.Format(nameof(Strings.RenamePatternReadyFormat), changing));
    }

    private static string Note(BatchRenameRow row)
    {
        var notes = new List<string>();
        if (row.Collision)
            notes.Add(Strings.RenamePatternNoteTaken);
        if (row.UsedModifiedDate)
            notes.Add(Strings.RenamePatternNoteNoCaptureDate);
        if (row.PartnerPath is not null)
            notes.Add(Strings.Format(nameof(Strings.RenamePatternNotePartnerFormat), Path.GetFileName(row.PartnerTargetPath)));
        return string.Join(" ", notes);
    }

    private async void RenameButton_Click(object sender, RoutedEventArgs e) => await RenameAsync();

    /// <summary>Renames the listed photos off the window's thread, then closes the window.</summary>
    internal async Task<RenameService.UndoEntry?> RenameAsync()
    {
        if (_renaming || _plan.Count == 0)
            return null;

        _renaming = true;
        RenameButton.IsEnabled = false;
        Workspace.IsEnabled = false;
        var moves = BatchRenamePlanner.Moves(_plan);
        SetStatus(Strings.Format(nameof(Strings.RenamePatternRenamingFormat), moves.Count));
        try
        {
            var entry = await Task.Run(() => _renames.CommitBatch(moves));
            if (entry is not null)
                Renamed?.Invoke(this, entry);
            Close();
            return entry;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException)
        {
            _renaming = false;
            Workspace.IsEnabled = true;
            SetStatus(Strings.Format(nameof(Strings.RenamePatternFailedFormat), ex.Message));
            await RefreshPreviewAsync();
            return null;
        }
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void SetStatus(string text) => StatusText.Text = text;
}
