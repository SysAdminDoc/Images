using System.Collections.ObjectModel;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Images.Localization;
using Images.Services;
using Microsoft.Extensions.Logging;

namespace Images.ViewModels;

/// <summary>
/// V110-09: the comic and archive reader's own state, moved out of MainViewModel: the four reading
/// modes (right to left, clean old scans, two-page spreads, continuous reading) with their saved
/// settings and the rule that spreads and continuous reading exclude each other, their labels, the
/// continuous reader's page list and the recently read books. Its properties carry MainViewModel's
/// names, so the viewer relays them unchanged. Reloading the page and toasts stay in the viewer.
/// </summary>
public sealed class ArchiveReaderController : ObservableObject, IDisposable
{
    private static readonly ILogger _log = Log.Get(nameof(ArchiveReaderController));

    private readonly Dispatcher _uiDispatcher;
    private readonly Func<bool> _isDisposed;
    private readonly SettingsService _settings;
    private readonly SemaphoreSlim _continuousDecodeGate = new(2, 2);
    private bool _rightToLeft;
    private bool _oldScanFilterEnabled;
    private bool _spreadModeEnabled;
    private bool _continuousModeEnabled;

    public ArchiveReaderController(Dispatcher uiDispatcher, Func<bool> isDisposed, SettingsService settings)
    {
        _uiDispatcher = uiDispatcher ?? throw new ArgumentNullException(nameof(uiDispatcher));
        _isDisposed = isDisposed ?? throw new ArgumentNullException(nameof(isDisposed));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));

        _rightToLeft = _settings.GetBool(Keys.ArchiveRightToLeft, false);
        _oldScanFilterEnabled = _settings.GetBool(Keys.ArchiveOldScanFilter, false);
        _continuousModeEnabled = _settings.GetBool(Keys.ArchiveContinuousMode, false);
        _spreadModeEnabled = !_continuousModeEnabled && _settings.GetBool(Keys.ArchiveSpreadMode, false);
        if (_continuousModeEnabled && _settings.GetBool(Keys.ArchiveSpreadMode, false))
            _settings.SetBool(Keys.ArchiveSpreadMode, false);
    }

    public ObservableCollection<ArchiveReadPositionService.ArchiveReadHistoryItem> RecentArchiveBooks { get; } = new();

    public ObservableCollection<ArchiveContinuousPageItem> ContinuousArchivePages { get; } = new();

    public bool ArchiveRightToLeft => _rightToLeft;

    public bool ArchiveOldScanFilterEnabled => _oldScanFilterEnabled;

    public bool ArchiveSpreadModeEnabled => _spreadModeEnabled;

    public bool ArchiveContinuousModeEnabled => _continuousModeEnabled;

    public string LeftBookPageTurnTooltip => _rightToLeft ? Strings.MainArchiveNextPage : Strings.MainArchivePrevPage;
    public string RightBookPageTurnTooltip => _rightToLeft ? Strings.MainArchivePrevPage : Strings.MainArchiveNextPage;
    public string ArchivePageTurnModeText => _rightToLeft ? Strings.MainArchiveRtlTurns : Strings.MainArchiveLtrTurns;
    public string ArchivePageTurnModeHint => _rightToLeft
        ? Strings.MainArchiveRtlHint
        : Strings.MainArchiveLtrHint;
    public string ArchiveOldScanFilterText => _oldScanFilterEnabled ? Strings.MainArchiveCleanScansOn : Strings.MainArchiveCleanScans;
    public string ArchiveOldScanFilterHint => Strings.MainArchiveCleanScansHint;
    public string ArchiveSpreadModeText => _spreadModeEnabled ? Strings.MainArchiveSpreadsOn : Strings.MainArchiveSpreads;
    public string ArchiveSpreadModeHint => _rightToLeft
        ? Strings.MainArchiveSpreadHintRtl
        : Strings.MainArchiveSpreadHintLtr;
    public string ArchiveContinuousModeText => _continuousModeEnabled
        ? Strings.MainArchiveContinuousOn
        : Strings.MainArchiveContinuous;
    public string ArchiveContinuousModeHint => Strings.MainArchiveContinuousHint;

    /// <summary>Turns right-to-left page turns on or off and saves it. False when nothing changed.</summary>
    public bool SetRightToLeft(bool value)
    {
        if (!ApplyRightToLeft(value)) return false;
        _settings.SetBool(Keys.ArchiveRightToLeft, value);
        return true;
    }

    /// <summary>Takes a right-to-left value already saved (the settings window). False when nothing changed.</summary>
    public bool ApplyRightToLeft(bool value)
    {
        if (_rightToLeft == value) return false;
        _rightToLeft = value;
        Raise(nameof(ArchiveRightToLeft));
        Raise(nameof(LeftBookPageTurnTooltip));
        Raise(nameof(RightBookPageTurnTooltip));
        Raise(nameof(ArchivePageTurnModeText));
        Raise(nameof(ArchivePageTurnModeHint));
        Raise(nameof(ArchiveSpreadModeHint));
        return true;
    }

    public bool SetOldScanFilter(bool value)
    {
        if (!ApplyOldScanFilter(value)) return false;
        _settings.SetBool(Keys.ArchiveOldScanFilter, value);
        return true;
    }

    public bool ApplyOldScanFilter(bool value)
    {
        if (_oldScanFilterEnabled == value) return false;
        _oldScanFilterEnabled = value;
        Raise(nameof(ArchiveOldScanFilterEnabled));
        Raise(nameof(ArchiveOldScanFilterText));
        Raise(nameof(ArchiveOldScanFilterHint));
        return true;
    }

    /// <summary>
    /// Turns two-page spreads on or off and saves it. Turning them on ends continuous reading and
    /// clears its pages; <paramref name="endedContinuous"/> says so.
    /// </summary>
    public bool SetSpreadMode(bool value, out bool endedContinuous)
    {
        endedContinuous = false;
        if (_spreadModeEnabled == value) return false;

        _spreadModeEnabled = value;
        Raise(nameof(ArchiveSpreadModeEnabled));
        _settings.SetBool(Keys.ArchiveSpreadMode, value);
        if (value && _continuousModeEnabled)
        {
            _continuousModeEnabled = false;
            _settings.SetBool(Keys.ArchiveContinuousMode, false);
            ClearContinuousPages();
            RaiseContinuousMode();
            endedContinuous = true;
        }

        Raise(nameof(ArchiveSpreadModeText));
        Raise(nameof(ArchiveSpreadModeHint));
        return true;
    }

    /// <summary>
    /// Turns continuous reading on or off and saves it. Turning it on ends two-page spreads;
    /// <paramref name="wasSpread"/> says whether they were on.
    /// </summary>
    public bool SetContinuousMode(bool value, out bool wasSpread)
    {
        wasSpread = _spreadModeEnabled;
        if (_continuousModeEnabled == value) return false;

        _continuousModeEnabled = value;
        Raise(nameof(ArchiveContinuousModeEnabled));
        _settings.SetBool(Keys.ArchiveContinuousMode, value);
        if (value && wasSpread)
        {
            _spreadModeEnabled = false;
            _settings.SetBool(Keys.ArchiveSpreadMode, false);
            RaiseSpreadMode();
        }

        RaiseContinuousMode();
        return true;
    }

    /// <summary>
    /// Takes the reading modes already saved (the settings window); continuous reading wins over
    /// spreads, and the setting is corrected to match.
    /// </summary>
    public (bool ContinuousChanged, bool SpreadChanged) ApplyReadingModes(bool spreadMode, bool continuousMode)
    {
        if (continuousMode && spreadMode)
        {
            spreadMode = false;
            _settings.SetBool(Keys.ArchiveSpreadMode, false);
        }

        var continuousChanged = _continuousModeEnabled != continuousMode;
        if (continuousChanged)
        {
            _continuousModeEnabled = continuousMode;
            RaiseContinuousMode();
        }

        var spreadChanged = _spreadModeEnabled != spreadMode;
        if (spreadChanged)
        {
            _spreadModeEnabled = spreadMode;
            RaiseSpreadMode();
        }

        return (continuousChanged, spreadChanged);
    }

    /// <summary>
    /// Lists every page of the open book for the continuous reader. Pages decode lazily, two at a
    /// time; the page on screen is seeded so it doesn't decode twice.
    /// </summary>
    public void RebuildContinuousPages(string path, int pageCount, int pageIndex, BitmapSource? currentPage, string? password)
    {
        ClearContinuousPages();
        // A closing viewer has disposed the decode gate the pages would wait on.
        if (_isDisposed())
            return;

        var cleanOldScans = _oldScanFilterEnabled;
        for (var index = 0; index < pageCount; index++)
        {
            var item = new ArchiveContinuousPageItem(
                index,
                pageCount,
                (page, cancellationToken) => LoadContinuousPageAsync(
                    path,
                    page,
                    password,
                    cleanOldScans,
                    cancellationToken));

            if (index == pageIndex && currentPage is not null)
                item.Seed(currentPage);

            ContinuousArchivePages.Add(item);
        }
    }

    public void ClearContinuousPages()
    {
        foreach (var page in ContinuousArchivePages)
            page.Dispose();
        ContinuousArchivePages.Clear();
    }

    public void RefreshReadHistory()
    {
        // The list is bound to the UI, so it changes on the UI thread.
        if (!_uiDispatcher.CheckAccess())
        {
            _uiDispatcher.BeginInvoke(RefreshReadHistory);
            return;
        }

        var fresh = ArchiveReadPositionService.GetRecentArchives(_settings);
        RecentArchiveBooks.Clear();
        foreach (var item in fresh) RecentArchiveBooks.Add(item);
    }

    public void Dispose()
    {
        ClearContinuousPages();
        _continuousDecodeGate.Dispose();
    }

    private void RaiseSpreadMode()
    {
        Raise(nameof(ArchiveSpreadModeEnabled));
        Raise(nameof(ArchiveSpreadModeText));
        Raise(nameof(ArchiveSpreadModeHint));
    }

    private void RaiseContinuousMode()
    {
        Raise(nameof(ArchiveContinuousModeEnabled));
        Raise(nameof(ArchiveContinuousModeText));
        Raise(nameof(ArchiveContinuousModeHint));
    }

    private async Task<BitmapSource> LoadContinuousPageAsync(
        string path,
        int pageIndex,
        string? password,
        bool cleanOldScans,
        CancellationToken cancellationToken)
    {
        await _continuousDecodeGate.WaitAsync(cancellationToken);
        try
        {
            var result = await Task.Run(
                () => ImageLoader.Load(
                    path,
                    pageIndex,
                    archiveSpreadMode: false,
                    archiveRightToLeft: false,
                    archivePassword: password),
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var bitmap = result.Image as BitmapSource
                ?? throw new InvalidOperationException("The archive page did not decode to a bitmap.");
            return cleanOldScans ? ScanFilterService.ApplyOldScanFilter(bitmap) : bitmap;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.LogError(ex, "Continuous archive page {PageNumber} failed to decode: {Message}", pageIndex + 1, ex.Message);
            throw;
        }
        finally
        {
            _continuousDecodeGate.Release();
        }
    }
}
