using System.IO;
using System.Windows.Input;
using Images.Localization;
using Images.Services;
using Microsoft.Extensions.Logging;

namespace Images.ViewModels;

public sealed record ContactSheetSize(string Label, int Width, int Height);

/// <summary>Draws the sheet. Runs off the UI thread and reports how many photos it has reached.</summary>
internal delegate ContactSheetResult ContactSheetRenderer(
    IReadOnlyList<string> photos,
    ContactSheetOptions options,
    string outputPath,
    IProgress<int> progress,
    CancellationToken cancellationToken);

/// <summary>Lays the photos someone is looking at out on one picture and saves it.</summary>
public sealed class ContactSheetViewModel : ObservableObject
{
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(ContactSheetViewModel));
    private static readonly string[] OutputExtensions = [".png", ".jpg", ".jpeg", ".tif", ".tiff"];

    private readonly IReadOnlyList<string> _photos;
    private readonly ContactSheetOptions _theme;
    private readonly Func<string?> _pickOutput;
    private readonly Action<string> _openFile;
    private readonly ContactSheetRenderer _render;
    private CancellationTokenSource? _saving;
    private int _columns;
    private ContactSheetSize _size;
    private bool _showFileNames = true;
    private bool _showDimensions;
    private string _cornerText = "";
    private string? _savedPath;
    private string _statusText = "";
    private ToolStatusTone _statusTone;

    /// <param name="theme">Carries the colors for the sheet; the layout is filled in here.</param>
    internal ContactSheetViewModel(
        IReadOnlyList<string> photos,
        ContactSheetOptions theme,
        Func<string?> pickOutput,
        Action<string> openFile,
        ContactSheetRenderer? render = null)
    {
        _photos = photos;
        _theme = theme;
        _pickOutput = pickOutput;
        _openFile = openFile;
        _render = render ?? Render;
        Sizes =
        [
            new(Strings.ContactSheetSizeSmall, 200, 150),
            new(Strings.ContactSheetSizeMedium, 300, 225),
            new(Strings.ContactSheetSizeLarge, 480, 360)
        ];
        _size = Sizes[1];
        _columns = theme.Columns;

        SaveCommand = new AsyncRelayCommand(SaveAsync, () => IsIdle && CanFit);
        CancelCommand = new RelayCommand(Cancel, () => !IsIdle);
        OpenSheetCommand = new RelayCommand(OpenSheet, () => IsIdle && HasSavedSheet);
        SetStatus(Strings.ContactSheetReady);
    }

    public IReadOnlyList<int> ColumnChoices { get; } = [2, 3, 4, 5, 6, 8, 10, 12];

    public IReadOnlyList<ContactSheetSize> Sizes { get; }

    public ICommand SaveCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand OpenSheetCommand { get; }

    public int Columns
    {
        get => _columns;
        set { if (Set(ref _columns, value)) RaiseLayout(); }
    }

    public ContactSheetSize Size
    {
        get => _size;
        set { if (value is not null && Set(ref _size, value)) RaiseLayout(); }
    }

    public bool ShowFileNames
    {
        get => _showFileNames;
        set => Set(ref _showFileNames, value);
    }

    public bool ShowDimensions
    {
        get => _showDimensions;
        set => Set(ref _showDimensions, value);
    }

    public string CornerText
    {
        get => _cornerText;
        set => Set(ref _cornerText, value ?? "");
    }

    /// <summary>False when the photos need a sheet that is larger than a picture may be.</summary>
    public bool CanFit => !PlanLayout().IsEmpty;

    public string LayoutText
    {
        get
        {
            var plan = PlanLayout();
            return plan.IsEmpty
                ? Strings.ContactSheetTooLarge
                : Strings.Format(nameof(Strings.ContactSheetLayoutFormat), plan.Cells.Count, plan.Columns, plan.Rows, plan.SheetWidthPx, plan.SheetHeightPx);
        }
    }

    public bool IsIdle => _saving is null;

    public bool HasSavedSheet => _savedPath is not null;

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

    internal ContactSheetOptions CreateOptions() => _theme with
    {
        Columns = Columns,
        ThumbnailWidth = Size.Width,
        ThumbnailHeight = Size.Height,
        ShowFilename = ShowFileNames,
        ShowDimensions = ShowDimensions,
        WatermarkText = string.IsNullOrWhiteSpace(CornerText) ? null : CornerText.Trim()
    };

    // Captions read the photos, so the preview of the layout leaves them out.
    private ContactSheetPlan PlanLayout()
        => new ContactSheetService().Plan(_photos, CreateOptions() with { ShowFilename = false, ShowDimensions = false });

    private void RaiseLayout()
    {
        Raise(nameof(CanFit));
        Raise(nameof(LayoutText));
        CommandManager.InvalidateRequerySuggested();
    }

    internal async Task SaveAsync()
    {
        if (!IsIdle || !CanFit || _pickOutput() is not { Length: > 0 } picked) return;

        var output = Path.GetFullPath(picked);
        if (!OutputExtensions.Contains(Path.GetExtension(output), StringComparer.OrdinalIgnoreCase))
        {
            SetStatus(Strings.ContactSheetUnsupportedType, ToolStatusTone.Warning);
            return;
        }

        if (_photos.Contains(output, StringComparer.OrdinalIgnoreCase))
        {
            SetStatus(Strings.ContactSheetWouldReplacePhoto, ToolStatusTone.Warning);
            return;
        }

        var options = CreateOptions();
        using var saving = new CancellationTokenSource();
        SetSaving(saving);
        SetStatus(Strings.Format(nameof(Strings.ContactSheetProgressFormat), 0, _photos.Count), ToolStatusTone.Busy);
        var progress = new Progress<int>(count =>
        {
            // Progress posts can land after the save ends; only the running save may write.
            if (ReferenceEquals(_saving, saving))
                SetStatus(Strings.Format(nameof(Strings.ContactSheetProgressFormat), count, _photos.Count), ToolStatusTone.Busy);
        });

        ContactSheetResult result;
        try
        {
            result = await Task.Run(() => _render(_photos, options, output, progress, saving.Token));
        }
        catch (OperationCanceledException)
        {
            SetSaving(null);
            SetStatus(Strings.ContactSheetCanceled, ToolStatusTone.Warning);
            return;
        }
        catch (Exception ex)
        {
            Log.LogError(ex, "Could not make a contact sheet");
            result = new ContactSheetResult(false, null, 0, ex.Message);
        }

        if (result.Success)
        {
            _savedPath = output;
            Raise(nameof(HasSavedSheet));
        }

        SetSaving(null);
        if (!result.Success)
            SetStatus(Strings.Format(nameof(Strings.ContactSheetFailedFormat), result.Message), ToolStatusTone.Error);
        else if (result.MissingCount > 0)
            SetStatus(Strings.Format(nameof(Strings.ContactSheetSavedWithGapsFormat), Path.GetFileName(output), result.MissingCount, result.CellCount), ToolStatusTone.Warning);
        else
            SetStatus(Strings.Format(nameof(Strings.ContactSheetSavedFormat), Path.GetFileName(output), result.CellCount));
    }

    private void OpenSheet()
    {
        if (_savedPath is null) return;

        try
        {
            _openFile(_savedPath);
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Could not open the saved contact sheet");
            SetStatus(Strings.Format(nameof(Strings.ContactSheetOpenFailedFormat), ex.Message), ToolStatusTone.Error);
        }
    }

    private static ContactSheetResult Render(
        IReadOnlyList<string> photos,
        ContactSheetOptions options,
        string outputPath,
        IProgress<int> progress,
        CancellationToken cancellationToken)
    {
        var service = new ContactSheetService();
        return service.Render(service.Plan(photos, options), outputPath, options, cancellationToken, progress);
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
