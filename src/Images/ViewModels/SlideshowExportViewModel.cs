using System.IO;
using System.Windows.Input;
using Images.Localization;
using Images.Services;
using Microsoft.Extensions.Logging;

namespace Images.ViewModels;

public sealed record SlideshowExportSize(string Label, int MaxEdge)
{
    public override string ToString() => Label;
}

/// <summary>Packs the pictures into a player. Runs off the UI thread and reports how many it has reached.</summary>
internal delegate SlideshowPlayerResult SlideshowPlayerExporter(
    IReadOnlyList<string> photos,
    string outputPath,
    SlideshowPlayerOptions options,
    IProgress<int> progress,
    CancellationToken cancellationToken);

/// <summary>V30-34: saves the pictures someone is looking at as a slideshow that plays without Images.</summary>
public sealed class SlideshowExportViewModel : ObservableObject
{
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(SlideshowExportViewModel));

    private readonly IReadOnlyList<string> _photos;
    private readonly Func<string?> _pickOutput;
    private readonly Action<string> _revealFile;
    private readonly SlideshowPlayerExporter _export;
    private CancellationTokenSource? _saving;
    private int _secondsPerPicture;
    private SlideshowExportSize _size;
    private bool _loop;
    private string? _savedPath;
    private string _statusText = "";
    private ToolStatusTone _statusTone;

    internal SlideshowExportViewModel(
        IReadOnlyList<string> photos,
        int secondsPerPicture,
        bool loop,
        Func<string?> pickOutput,
        Action<string> revealFile,
        SlideshowPlayerExporter? export = null)
    {
        _photos = photos;
        _pickOutput = pickOutput;
        _revealFile = revealFile;
        _export = export ?? SlideshowPlayerExportService.Export;
        _loop = loop;

        // The slideshow's own timing comes first, so the player keeps the pace someone already picked.
        var seconds = Math.Clamp(secondsPerPicture, 1, 60);
        SecondsChoices = new[] { 2, 3, 4, 5, 7, 10, 15, 20, 30, 60 }.Append(seconds).Distinct().Order().ToArray();
        _secondsPerPicture = seconds;
        Sizes =
        [
            new(Strings.SlideshowExportSizeFullHd, 1920),
            new(Strings.SlideshowExportSizeQhd, 2560),
            new(Strings.SlideshowExportSize4K, 3840)
        ];
        _size = Sizes[1];

        SaveCommand = new AsyncRelayCommand(SaveAsync, () => IsIdle && _photos.Count > 0);
        CancelCommand = new RelayCommand(Cancel, () => !IsIdle);
        ShowInFolderCommand = new RelayCommand(ShowInFolder, () => IsIdle && HasSavedPlayer);
        SetStatus(Strings.SlideshowExportReady);
    }

    public IReadOnlyList<int> SecondsChoices { get; }

    public IReadOnlyList<SlideshowExportSize> Sizes { get; }

    public ICommand SaveCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand ShowInFolderCommand { get; }

    public int SecondsPerPicture
    {
        get => _secondsPerPicture;
        set { if (Set(ref _secondsPerPicture, Math.Clamp(value, 1, 60))) Raise(nameof(SummaryText)); }
    }

    public SlideshowExportSize Size
    {
        get => _size;
        set { if (value is not null) Set(ref _size, value); }
    }

    public bool Loop
    {
        get => _loop;
        set => Set(ref _loop, value);
    }

    public string SummaryText
    {
        get
        {
            var running = TimeSpan.FromSeconds((double)_photos.Count * SecondsPerPicture);
            return Strings.Format(nameof(Strings.SlideshowExportSummaryFormat), _photos.Count, running.ToString(running.TotalHours >= 1 ? @"h\:mm\:ss" : @"m\:ss"));
        }
    }

    public bool IsIdle => _saving is null;

    public bool HasSavedPlayer => _savedPath is not null;

    public string StatusText
    {
        get => _statusText;
        private set => Set(ref _statusText, value);
    }

    public ToolStatusTone StatusTone
    {
        get => _statusTone;
        private set => Set(ref _statusTone, value);
    }

    public void Cancel() => _saving?.Cancel();

    internal SlideshowPlayerOptions CreateOptions() => new(SecondsPerPicture, Loop, Size.MaxEdge);

    internal async Task SaveAsync()
    {
        if (!IsIdle || _photos.Count == 0 || _pickOutput() is not { Length: > 0 } picked) return;

        var output = Path.GetFullPath(picked);
        if (!string.Equals(Path.GetExtension(output), ".exe", StringComparison.OrdinalIgnoreCase))
        {
            SetStatus(Strings.SlideshowExportNeedsExe, ToolStatusTone.Warning);
            return;
        }

        if (_photos.Contains(output, StringComparer.OrdinalIgnoreCase))
        {
            SetStatus(Strings.SlideshowExportWouldReplacePhoto, ToolStatusTone.Warning);
            return;
        }

        var options = CreateOptions();
        using var saving = new CancellationTokenSource();
        SetSaving(saving);
        SetStatus(Strings.Format(nameof(Strings.SlideshowExportProgressFormat), 0, _photos.Count), ToolStatusTone.Busy);
        var progress = new Progress<int>(count =>
        {
            // Progress posts can land after the save ends; only the running save may write.
            if (ReferenceEquals(_saving, saving))
                SetStatus(Strings.Format(nameof(Strings.SlideshowExportProgressFormat), count, _photos.Count), ToolStatusTone.Busy);
        });

        SlideshowPlayerResult result;
        try
        {
            result = await Task.Run(() => _export(_photos, output, options, progress, saving.Token));
        }
        catch (OperationCanceledException)
        {
            SetSaving(null);
            SetStatus(Strings.SlideshowExportCanceled, ToolStatusTone.Warning);
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            Log.LogError(ex, "Could not save a slideshow player");
            SetSaving(null);
            SetStatus(Strings.Format(nameof(Strings.SlideshowExportFailedFormat), ex.Message), ToolStatusTone.Error);
            return;
        }

        _savedPath = output;
        Raise(nameof(HasSavedPlayer));
        SetSaving(null);
        var megabytes = result.Bytes / (1024.0 * 1024.0);
        if (result.SkippedCount > 0)
            SetStatus(Strings.Format(nameof(Strings.SlideshowExportSavedWithSkipsFormat), Path.GetFileName(output), megabytes, result.PictureCount, result.SkippedCount), ToolStatusTone.Warning);
        else
            SetStatus(Strings.Format(nameof(Strings.SlideshowExportSavedFormat), Path.GetFileName(output), megabytes, result.PictureCount));
    }

    private void ShowInFolder()
    {
        if (_savedPath is null) return;

        try
        {
            _revealFile(_savedPath);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log.LogWarning(ex, "Could not show the saved slideshow player");
            SetStatus(Strings.Format(nameof(Strings.SlideshowExportOpenFailedFormat), ex.Message), ToolStatusTone.Error);
        }
    }

    private void SetSaving(CancellationTokenSource? saving)
    {
        _saving = saving;
        Raise(nameof(IsIdle));
        CommandManager.InvalidateRequerySuggested();
    }

    private void SetStatus(string message, ToolStatusTone tone = ToolStatusTone.Good)
    {
        StatusTone = tone;
        StatusText = message;
    }
}
