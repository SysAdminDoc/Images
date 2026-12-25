using System.Globalization;
using System.Windows.Documents;
using System.Windows.Input;
using Images.Localization;
using Images.Services;
using Microsoft.Extensions.Logging;

namespace Images.ViewModels;

/// <summary>A grid (columns by rows that fill the page) or a print size in inches (a picture package).</summary>
public sealed record PrintLayoutPreset(string Label, int Columns, int Rows, double WidthInches = 0, double HeightInches = 0)
{
    public override string ToString() => Label;
}

public sealed record PrintAlignmentChoice(string Label, PrintAlignment Alignment)
{
    public override string ToString() => Label;
}

/// <summary>Sends a paginated layout to a printer. False when the person canceled.</summary>
internal delegate Task<bool> PrintLayoutPrinter(DocumentPaginator paginator, ContactSheetPageOptions page, string title);

/// <summary>
/// V50-31: lays several of the photos someone is looking at out on each sheet of paper, shows the
/// page the printer will get and prints it.
/// </summary>
public sealed class PrintLayoutViewModel : ObservableObject
{
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(PrintLayoutViewModel));

    private readonly IReadOnlyList<string> _photos;
    private readonly PrintLayoutPrinter _print;
    private readonly Func<DateTime> _today;
    private PrintLayoutPreset _preset;
    private ContactSheetPaperChoice _paper;
    private bool _landscape;
    private ContactSheetMarginChoice _margin;
    private PrintAlignmentChoice _alignment;
    private bool _fill;
    private bool _showFileNames;
    private bool _showDimensions;
    private bool _showDateTaken;
    private string _header = "";
    private string _footer = "";
    private int _pageIndex;
    private object? _previewPage;
    private CancellationTokenSource? _previewing;
    private bool _printing;
    private string _statusText = "";
    private ToolStatusTone _statusTone;

    internal PrintLayoutViewModel(IReadOnlyList<string> photos, PrintLayoutPrinter? print = null, Func<DateTime>? today = null)
    {
        _photos = photos;
        _print = print ?? PrintService.PrintPagesAsync;
        _today = today ?? (() => DateTime.Now);
        Presets =
        [
            new(Strings.PrintLayoutPresetOne, 1, 1),
            new(Strings.Format(nameof(Strings.PrintLayoutPresetGridFormat), 2, 1, 2), 1, 2),
            new(Strings.Format(nameof(Strings.PrintLayoutPresetGridFormat), 4, 2, 2), 2, 2),
            new(Strings.Format(nameof(Strings.PrintLayoutPresetGridFormat), 6, 2, 3), 2, 3),
            new(Strings.Format(nameof(Strings.PrintLayoutPresetGridFormat), 9, 3, 3), 3, 3),
            new(Strings.Format(nameof(Strings.PrintLayoutPresetGridFormat), 12, 3, 4), 3, 4),
            new(Strings.Format(nameof(Strings.PrintLayoutPresetGridFormat), 20, 4, 5), 4, 5),
            new(Strings.Format(nameof(Strings.PrintLayoutPresetSizeFormat), 8, 10), 1, 1, 8, 10),
            new(Strings.Format(nameof(Strings.PrintLayoutPresetSizeFormat), 5, 7), 1, 1, 5, 7),
            new(Strings.Format(nameof(Strings.PrintLayoutPresetSizeFormat), 4, 6), 1, 1, 4, 6),
            new(Strings.Format(nameof(Strings.PrintLayoutPresetSizeFormat), 3.5, 5), 1, 1, 3.5, 5),
            new(Strings.PrintLayoutPresetWallet, 1, 1, 2.5, 3.5)
        ];
        _preset = Presets[4];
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
        Alignments =
        [
            new(Strings.PrintLayoutAlignCenter, PrintAlignment.Center),
            new(Strings.PrintLayoutAlignTop, PrintAlignment.Top),
            new(Strings.PrintLayoutAlignBottom, PrintAlignment.Bottom)
        ];
        _alignment = Alignments[0];

        PrintCommand = new AsyncRelayCommand(PrintAsync, () => IsIdle && CanPrint);
        PreviousPageCommand = new RelayCommand(() => PageIndex--, () => PageIndex > 0);
        NextPageCommand = new RelayCommand(() => PageIndex++, () => PageIndex < PageCount - 1);
        SetStatus(Strings.PrintLayoutReady);
    }

    public IReadOnlyList<PrintLayoutPreset> Presets { get; }
    public IReadOnlyList<ContactSheetPaperChoice> Papers { get; }
    public IReadOnlyList<ContactSheetMarginChoice> Margins { get; }
    public IReadOnlyList<PrintAlignmentChoice> Alignments { get; }

    public ICommand PrintCommand { get; }
    public ICommand PreviousPageCommand { get; }
    public ICommand NextPageCommand { get; }

    public PrintLayoutPreset Preset
    {
        get => _preset;
        set { if (value is not null && Set(ref _preset, value)) LayoutChanged(); }
    }

    public ContactSheetPaperChoice Paper
    {
        get => _paper;
        set { if (value is not null && Set(ref _paper, value)) LayoutChanged(); }
    }

    public bool Landscape
    {
        get => _landscape;
        set { if (Set(ref _landscape, value)) LayoutChanged(); }
    }

    public ContactSheetMarginChoice Margin
    {
        get => _margin;
        set { if (value is not null && Set(ref _margin, value)) LayoutChanged(); }
    }

    public PrintAlignmentChoice Alignment
    {
        get => _alignment;
        set { if (value is not null && Set(ref _alignment, value)) LayoutChanged(); }
    }

    /// <summary>Crops each photo to fill its cell instead of fitting it whole.</summary>
    public bool Fill
    {
        get => _fill;
        set
        {
            if (!Set(ref _fill, value)) return;
            Raise(nameof(CanAlign));
            LayoutChanged();
        }
    }

    public bool CanAlign => !Fill;

    public bool ShowFileNames
    {
        get => _showFileNames;
        set { if (Set(ref _showFileNames, value)) LayoutChanged(); }
    }

    public bool ShowDimensions
    {
        get => _showDimensions;
        set { if (Set(ref _showDimensions, value)) LayoutChanged(); }
    }

    public bool ShowDateTaken
    {
        get => _showDateTaken;
        set { if (Set(ref _showDateTaken, value)) LayoutChanged(); }
    }

    public string Header
    {
        get => _header;
        set { if (Set(ref _header, value ?? "")) LayoutChanged(); }
    }

    public string Footer
    {
        get => _footer;
        set { if (Set(ref _footer, value ?? "")) LayoutChanged(); }
    }

    public int PageIndex
    {
        get => _pageIndex;
        set
        {
            var clamped = Math.Clamp(value, 0, Math.Max(0, PageCount - 1));
            if (!Set(ref _pageIndex, clamped)) return;
            Raise(nameof(PageText));
            CommandManager.InvalidateRequerySuggested();
            _ = RefreshPreviewAsync();
        }
    }

    public int PageCount => Plan().PageCount;

    public string PageText => Strings.Format(nameof(Strings.PrintLayoutPageFormat), PageIndex + 1, Math.Max(1, PageCount));

    public bool CanPrint => !Plan().IsEmpty;

    public string LayoutText
    {
        get
        {
            var plan = Plan();
            if (plan.IsEmpty)
                return CreateOptions().Page!.IsPrintSize ? Strings.PrintLayoutSizeDoesNotFit : Strings.ContactSheetPdfTooSmall;
            return plan.PageCount == 1
                ? Strings.Format(nameof(Strings.ContactSheetPdfLayoutOnePageFormat), plan.Cells.Count, plan.Layout!.Columns, plan.Layout.Rows)
                : Strings.Format(nameof(Strings.ContactSheetPdfLayoutFormat), plan.Cells.Count, plan.PageCount, plan.Layout!.Columns, plan.Layout.Rows);
        }
    }

    /// <summary>The page being previewed, built by the same code that builds the printed page.</summary>
    public object? PreviewPage
    {
        get => _previewPage;
        private set => Set(ref _previewPage, value);
    }

    public bool IsIdle => !_printing;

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

    internal ContactSheetOptions CreateOptions() => new(
        Columns: Preset.Columns,
        ShowFilename: ShowFileNames,
        ShowDimensions: ShowDimensions,
        ShowDateTaken: ShowDateTaken,
        Page: new ContactSheetPageOptions(Paper.Paper, Landscape, Margin.Inches, Preset.Rows, Header.Trim(), Footer.Trim(), Preset.WidthInches, Preset.HeightInches));

    internal ContactSheetPagePlan Plan() => new ContactSheetService().PlanPages(_photos, CreateOptions());

    internal DocumentPaginator CreatePaginator()
        => new PhotoLayoutPaginator(Plan(), CreateOptions(), Alignment.Alignment, Fill, _today());

    /// <summary>Called when the window opens, then again whenever the layout or page changes.</summary>
    internal async Task RefreshPreviewAsync()
    {
        // _previewing is set only while its own refresh runs, so it's never a disposed source.
        _previewing?.Cancel();
        _previewing = null;
        var plan = Plan();
        if (plan.IsEmpty)
        {
            PreviewPage = null;
            return;
        }

        using var previewing = new CancellationTokenSource();
        _previewing = previewing;
        var options = CreateOptions();
        var page = Math.Min(PageIndex, plan.PageCount - 1);
        var fill = Fill;
        var alignment = Alignment.Alignment;
        try
        {
            var contents = await Task.Run(() => PrintService.DecodePage(plan, options, page, fill, previewing.Token), previewing.Token);
            if (!ReferenceEquals(_previewing, previewing))
                return;
            PreviewPage = PrintService.BuildPage(plan, options, page, contents, alignment, fill, _today());
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            Log.LogWarning(ex, "Could not build the print preview");
            SetStatus(Strings.Format(nameof(Strings.PrintLayoutFailedFormat), ex.Message), ToolStatusTone.Error);
        }
        finally
        {
            if (ReferenceEquals(_previewing, previewing))
                _previewing = null;
        }
    }

    internal async Task PrintAsync()
    {
        if (!IsIdle || !CanPrint) return;

        SetPrinting(true);
        SetStatus(Strings.PrintLayoutPrinting, ToolStatusTone.Busy);
        try
        {
            var page = CreateOptions().Page!;
            var title = _photos.Count == 1 ? System.IO.Path.GetFileName(_photos[0]) : Strings.PrintLayoutWindowTitle;
            if (await _print(CreatePaginator(), page, title))
                SetStatus(Strings.PrintLayoutSent);
            else
                SetStatus(Strings.PrintLayoutCanceled, ToolStatusTone.Warning);
        }
        catch (Exception ex)
        {
            Log.LogError(ex, "Could not print a layout");
            SetStatus(Strings.Format(nameof(Strings.PrintLayoutFailedFormat), ex.Message), ToolStatusTone.Error);
        }
        finally
        {
            SetPrinting(false);
        }
    }

    public void Cancel() => _previewing?.Cancel();

    private void LayoutChanged()
    {
        Raise(nameof(LayoutText));
        Raise(nameof(CanPrint));
        Raise(nameof(PageCount));
        if (PageIndex > Math.Max(0, PageCount - 1))
            PageIndex = Math.Max(0, PageCount - 1);
        Raise(nameof(PageText));
        CommandManager.InvalidateRequerySuggested();
        _ = RefreshPreviewAsync();
    }

    private void SetPrinting(bool printing)
    {
        _printing = printing;
        Raise(nameof(IsIdle));
        CommandManager.InvalidateRequerySuggested();
    }

    private void SetStatus(string message, ToolStatusTone tone = ToolStatusTone.Good)
    {
        StatusTone = tone;
        StatusText = message;
    }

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
}
