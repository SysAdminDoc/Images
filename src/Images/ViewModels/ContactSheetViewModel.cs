using System.Globalization;
using System.IO;
using System.Windows.Input;
using Images.Localization;
using Images.Services;
using Microsoft.Extensions.Logging;

namespace Images.ViewModels;

public sealed record ContactSheetSize(string Label, int Width, int Height)
{
    public override string ToString() => Label;
}

public sealed record ContactSheetOutput(string Label, bool IsPdf)
{
    public override string ToString() => Label;
}

public sealed record ContactSheetPaperChoice(string Label, ContactSheetPaper Paper)
{
    public override string ToString() => Label;
}

public sealed record ContactSheetMarginChoice(string Label, double Inches)
{
    public override string ToString() => Label;
}

/// <summary>Draws the sheet. Runs off the UI thread and reports how many photos it has reached.</summary>
internal delegate ContactSheetResult ContactSheetRenderer(
    IReadOnlyList<string> photos,
    ContactSheetOptions options,
    string outputPath,
    IProgress<int> progress,
    CancellationToken cancellationToken);

/// <summary>Lays the photos someone is looking at out on one picture, or on PDF pages, and saves it.</summary>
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
    private bool _showDateTaken;
    private ContactSheetOutput _output;
    private ContactSheetPaperChoice _paper;
    private bool _landscape;
    private int _rows = 5;
    private ContactSheetMarginChoice _margin;
    private string _header = ContactSheetPageOptions.DefaultHeader;
    private string _footer = ContactSheetPageOptions.DefaultFooter;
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
        Outputs = [new(Strings.ContactSheetOutputPicture, false), new(Strings.ContactSheetOutputPdf, true)];
        _output = Outputs[0];
        Papers =
        [
            new(Strings.ContactSheetPaperLetter, ContactSheetPaper.Letter),
            new(Strings.ContactSheetPaperLegal, ContactSheetPaper.Legal),
            new(Strings.ContactSheetPaperTabloid, ContactSheetPaper.Tabloid),
            new(Strings.ContactSheetPaperA4, ContactSheetPaper.A4),
            new(Strings.ContactSheetPaperA3, ContactSheetPaper.A3)
        ];
        _paper = Papers.First(paper => paper.Paper == (IsMetricRegion() ? ContactSheetPaper.A4 : ContactSheetPaper.Letter));
        Margins =
        [
            new(Strings.ContactSheetMarginNarrow, 0.25),
            new(Strings.ContactSheetMarginNormal, 0.5),
            new(Strings.ContactSheetMarginWide, 1.0)
        ];
        _margin = Margins[1];

        SaveCommand = new AsyncRelayCommand(SaveAsync, () => IsIdle && CanFit);
        CancelCommand = new RelayCommand(Cancel, () => !IsIdle);
        OpenSheetCommand = new RelayCommand(OpenSheet, () => IsIdle && HasSavedSheet);
        SetStatus(Strings.ContactSheetReady);
    }

    public IReadOnlyList<int> ColumnChoices { get; } = [2, 3, 4, 5, 6, 8, 10, 12];

    public IReadOnlyList<ContactSheetSize> Sizes { get; }

    public IReadOnlyList<ContactSheetOutput> Outputs { get; }

    public IReadOnlyList<ContactSheetPaperChoice> Papers { get; }

    public IReadOnlyList<ContactSheetMarginChoice> Margins { get; }

    public IReadOnlyList<int> RowChoices { get; } = [2, 3, 4, 5, 6, 7, 8, 10, 12];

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

    // Each caption line takes room from the pictures on a page, so the PDF layout is redone.
    public bool ShowFileNames
    {
        get => _showFileNames;
        set { if (Set(ref _showFileNames, value)) RaiseLayout(); }
    }

    public bool ShowDimensions
    {
        get => _showDimensions;
        set { if (Set(ref _showDimensions, value)) RaiseLayout(); }
    }

    public bool ShowDateTaken
    {
        get => _showDateTaken;
        set { if (Set(ref _showDateTaken, value)) RaiseLayout(); }
    }

    public ContactSheetOutput Output
    {
        get => _output;
        set
        {
            if (value is null || !Set(ref _output, value)) return;
            Raise(nameof(IsPdf));
            RaiseLayout();
        }
    }

    /// <summary>V50-30: true when the sheet is saved as PDF pages instead of one picture.</summary>
    public bool IsPdf => _output.IsPdf;

    public ContactSheetPaperChoice Paper
    {
        get => _paper;
        set { if (value is not null && Set(ref _paper, value)) RaiseLayout(); }
    }

    public bool Landscape
    {
        get => _landscape;
        set { if (Set(ref _landscape, value)) RaiseLayout(); }
    }

    public int Rows
    {
        get => _rows;
        set { if (Set(ref _rows, value)) RaiseLayout(); }
    }

    public ContactSheetMarginChoice Margin
    {
        get => _margin;
        set { if (value is not null && Set(ref _margin, value)) RaiseLayout(); }
    }

    public string Header
    {
        get => _header;
        set { if (Set(ref _header, value ?? "")) RaiseLayout(); }
    }

    public string Footer
    {
        get => _footer;
        set { if (Set(ref _footer, value ?? "")) RaiseLayout(); }
    }

    public string CornerText
    {
        get => _cornerText;
        set => Set(ref _cornerText, value ?? "");
    }

    /// <summary>False when the photos need a sheet that is larger than a picture may be.</summary>
    public bool CanFit => IsPdf ? !PlanPages().IsEmpty : !PlanLayout().IsEmpty;

    public string LayoutText
    {
        get
        {
            if (IsPdf)
            {
                var pages = PlanPages();
                if (pages.IsEmpty)
                    return Strings.ContactSheetPdfTooSmall;
                return pages.PageCount == 1
                    ? Strings.Format(nameof(Strings.ContactSheetPdfLayoutOnePageFormat), pages.Cells.Count, pages.Layout!.Columns, pages.Layout.Rows)
                    : Strings.Format(nameof(Strings.ContactSheetPdfLayoutFormat), pages.Cells.Count, pages.PageCount, pages.Layout!.Columns, pages.Layout.Rows);
            }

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
        ShowDateTaken = ShowDateTaken,
        WatermarkText = IsPdf || string.IsNullOrWhiteSpace(CornerText) ? null : CornerText.Trim(),
        Page = IsPdf ? new ContactSheetPageOptions(Paper.Paper, Landscape, Margin.Inches, Rows, Header.Trim(), Footer.Trim()) : null
    };

    // Captions read the photos, so the preview of the layout leaves them out.
    private ContactSheetPlan PlanLayout()
        => new ContactSheetService().Plan(_photos, CreateOptions() with { ShowFilename = false, ShowDimensions = false, ShowDateTaken = false });

    // The page plan never opens a photo, so it can count the caption lines.
    private ContactSheetPagePlan PlanPages()
        => new ContactSheetService().PlanPages(_photos, CreateOptions());

    private static bool IsMetricRegion()
    {
        try
        {
            return RegionInfo.CurrentRegion.IsMetric;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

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
        var extension = Path.GetExtension(output);
        if (IsPdf && !string.Equals(extension, ".pdf", StringComparison.OrdinalIgnoreCase))
        {
            SetStatus(Strings.ContactSheetPdfOnly, ToolStatusTone.Warning);
            return;
        }

        if (!IsPdf && !OutputExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase))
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
        return options.Page is null
            ? service.Render(service.Plan(photos, options), outputPath, options, cancellationToken, progress)
            : PdfContactSheetWriter.Write(service.PlanPages(photos, options), outputPath, options, cancellationToken, progress);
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
