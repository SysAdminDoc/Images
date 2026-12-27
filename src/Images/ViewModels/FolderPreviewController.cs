using System.Globalization;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Images.Localization;
using Images.Services;

namespace Images.ViewModels;

public sealed class FolderPreviewController : IDisposable
{
    private readonly Dispatcher _uiDispatcher;
    private readonly Func<bool> _isDisposed;
    private readonly Func<string, CancellationToken, ImageSource?> _loadThumbnail;
    private readonly Func<string, BitmapSource, ImageSource?> _storeThumbnail;
    private readonly SemaphoreSlim _thumbnailDecodeGate = new(2);
    private CancellationTokenSource _previewCts = new();
    private int _generation;
    private int _currentIndex = -1;
    private int _thumbnailFailureCount;

    public FolderPreviewController(
        Dispatcher uiDispatcher,
        Func<bool> isDisposed,
        Func<string, CancellationToken, ImageSource?>? loadThumbnail = null,
        Func<string, BitmapSource, ImageSource?>? storeThumbnail = null)
    {
        _uiDispatcher = uiDispatcher;
        _isDisposed = isDisposed;
        _loadThumbnail = loadThumbnail ?? ((path, token) => ThumbnailCache.Instance.GetOrCreateImageSource(path, token));
        _storeThumbnail = storeThumbnail ?? ((path, page) => ThumbnailCache.Instance.StoreRendered(path, page));
    }

    public BulkObservableCollection<FolderPreviewItem> Items { get; } = new();

    // Looks a tile up by path without walking a list that can hold tens of thousands of them.
    private readonly Dictionary<string, FolderPreviewItem> _byPath = new(StringComparer.OrdinalIgnoreCase);

    public int ThumbnailFailureCount => _thumbnailFailureCount;
    public bool HasThumbnailFailures => ThumbnailFailureCount > 0;
    public string ThumbnailFailureStatusText => ThumbnailFailureCount == 1
        ? Strings.FolderThumbnailFailedOne
        : Strings.Format(nameof(Strings.FolderThumbnailFailedManyFormat), ThumbnailFailureCount);

    public event EventHandler? StateChanged;

    /// <summary>Only the failure count moved; the tiles themselves are the same.</summary>
    public event EventHandler? ThumbnailFailuresChanged;

    /// <param name="isRawJpegPair">Says which files stand for a RAW+JPEG pair, so their tiles carry the badge.</param>
    /// <param name="isHeifPair">Says which of those pairs hold a HEIF rather than a JPEG, so the badge says so.</param>
    public void Refresh(IReadOnlyList<string> files, int currentIndex, Func<string, bool>? isRawJpegPair = null, Func<string, bool>? isHeifPair = null)
    {
        if (CanUpdateCurrentItemInPlace(files) || TryReplaceOneItem(files, currentIndex, isRawJpegPair, isHeifPair))
        {
            UpdateCurrentItemInPlace(files, currentIndex);
            RaiseStateChanged();
            return;
        }

        var generation = ++_generation;
        var previousCts = _previewCts;
        previousCts.Cancel();
        _ = DisposeSourceLaterAsync(previousCts);
        _previewCts = new CancellationTokenSource();
        _currentIndex = currentIndex;
        ResetThumbnailFailures();

        if (files.Count < 2 || currentIndex < 0)
        {
            SetItems([]);
            RaiseStateChanged();
            return;
        }

        var token = _previewCts.Token;
        var count = files.Count;
        var items = new FolderPreviewItem[count];
        for (var index = 0; index < count; index++)
        {
            items[index] = new FolderPreviewItem(
                files[index],
                Path.GetFileName(files[index]),
                index + 1,
                count,
                index == currentIndex,
                isRawJpegPair?.Invoke(files[index]) == true,
                isHeifPair?.Invoke(files[index]) == true);
        }

        SetItems(items);
        for (var index = 0; index < count; index++)
        {
            if (ShouldPreloadThumbnail(count, currentIndex, index))
                QueueThumbnailLoad(items[index], generation, token);
        }

        RaiseStateChanged();
    }

    private void SetItems(IReadOnlyList<FolderPreviewItem> items)
    {
        _byPath.Clear();
        foreach (var item in items)
            _byPath.TryAdd(item.Path, item);
        Items.ReplaceAll(items);
    }

    private bool Holds(FolderPreviewItem item)
        => _byPath.TryGetValue(item.Path, out var held) && ReferenceEquals(held, item);

    public void Clear()
    {
        _generation++;
        _previewCts.Cancel();
        _currentIndex = -1;
        SetItems([]);
        ResetThumbnailFailures();
        RaiseStateChanged();
    }

    public void EnsureThumbnail(FolderPreviewItem? item)
    {
        if (_isDisposed() || item is null || !Holds(item)) return;
        QueueThumbnailLoad(item, _generation, _previewCts.Token);
    }

    /// <summary>
    /// Documents are never rendered for a tile on their own. Once someone opens one, its first page
    /// becomes the tile picture. Archives keep their type label, since a page can come from a
    /// password-protected book.
    /// </summary>
    public void UseOpenedPage(string path, BitmapSource page)
    {
        if (_isDisposed() || !page.IsFrozen || SupportedImageFormats.IsArchive(path)) return;
        if (FindItem(path) is not { HasThumbnail: false }) return;

        _ = BackgroundTaskTracker.Queue("folder-preview-opened-document", () =>
        {
            if (BackgroundDecodePolicy.GetHeldType(path) is null) return;
            if (_storeThumbnail(path, page) is not { } thumbnail) return;

            _ = _uiDispatcher.InvokeAsync(() =>
            {
                if (_isDisposed() || FindItem(path) is not { } item) return;
                ForgetThumbnailFailure(item);
                item.Thumbnail = thumbnail;
            });
        });
    }

    /// <summary>
    /// Brings a tile in line with the picture's saved edits. <paramref name="edited"/> is the open
    /// picture as shown with them, which becomes the tile. Null means the edits are gone, and the
    /// tile goes back to the thumbnail of the file as it is.
    /// </summary>
    public void UseEditedPicture(string path, BitmapSource? edited)
    {
        if (_isDisposed() || edited is { IsFrozen: false } || FindItem(path) is null) return;

        _ = BackgroundTaskTracker.Queue("folder-preview-edited-picture", () =>
        {
            var thumbnail = edited is null ? _loadThumbnail(path, CancellationToken.None) : _storeThumbnail(path, edited);
            if (thumbnail is null) return;

            _ = _uiDispatcher.InvokeAsync(() =>
            {
                if (_isDisposed() || FindItem(path) is not { } item) return;
                ForgetThumbnailFailure(item);
                item.Thumbnail = thumbnail;
            });
        });
    }

    private FolderPreviewItem? FindItem(string path)
        => _byPath.GetValueOrDefault(path);

    public ImageSource? ThumbnailFor(string path) => FindItem(path)?.Thumbnail;

    public static bool ShouldPreloadThumbnail(int count, int currentIndex, int index)
    {
        if (count <= 9)
            return true;

        var forward = (index - currentIndex + count) % count;
        var backward = (currentIndex - index + count) % count;
        return Math.Min(forward, backward) <= 4;
    }

    private bool CanUpdateCurrentItemInPlace(IReadOnlyList<string> files)
    {
        if (files.Count == 0 || Items.Count != files.Count)
            return false;

        for (var i = 0; i < files.Count; i++)
        {
            if (!string.Equals(Items[i].Path, files[i], StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    /// <summary>
    /// One file gave way to another in the same place, as when a RAW+JPEG pair switches between its
    /// two files. Only that tile is replaced, so the others keep their pictures and the strip
    /// doesn't blink.
    /// </summary>
    private bool TryReplaceOneItem(IReadOnlyList<string> files, int currentIndex, Func<string, bool>? isRawJpegPair, Func<string, bool>? isHeifPair)
    {
        if (files.Count < 2 || currentIndex < 0 || Items.Count != files.Count)
            return false;

        var changed = -1;
        for (var i = 0; i < files.Count; i++)
        {
            if (string.Equals(Items[i].Path, files[i], StringComparison.OrdinalIgnoreCase))
                continue;
            if (changed >= 0)
                return false;
            changed = i;
        }

        if (changed < 0)
            return false;

        var old = Items[changed];
        var replacement = new FolderPreviewItem(
            files[changed],
            Path.GetFileName(files[changed]),
            changed + 1,
            files.Count,
            changed == currentIndex,
            isRawJpegPair?.Invoke(files[changed]) == true,
            isHeifPair?.Invoke(files[changed]) == true);
        ForgetThumbnailFailure(old);
        if (Holds(old))
            _byPath.Remove(old.Path);
        _byPath[replacement.Path] = replacement;
        Items[changed] = replacement;
        return true;
    }

    private void UpdateCurrentItemInPlace(IReadOnlyList<string> files, int currentIndex)
    {
        var token = _previewCts.Token;
        var generation = _generation;
        var count = files.Count;

        if (_currentIndex >= 0 && _currentIndex < Items.Count && _currentIndex != currentIndex)
            Items[_currentIndex].IsCurrent = false;

        if (currentIndex >= 0 && currentIndex < Items.Count)
            Items[currentIndex].IsCurrent = true;

        _currentIndex = currentIndex;
        QueueNearbyThumbnails(count, currentIndex, generation, token);
    }

    private void QueueNearbyThumbnails(int count, int currentIndex, int generation, CancellationToken token)
    {
        if (count <= 0 || currentIndex < 0)
            return;

        if (count <= 9)
        {
            for (var index = 0; index < Items.Count; index++)
                QueueThumbnailLoad(Items[index], generation, token);
            return;
        }

        var queued = new HashSet<int>();
        for (var offset = -4; offset <= 4; offset++)
        {
            var index = (currentIndex + offset + count) % count;
            if (index >= 0 && index < Items.Count && queued.Add(index))
                QueueThumbnailLoad(Items[index], generation, token);
        }
    }

    private void QueueThumbnailLoad(FolderPreviewItem item, int generation, CancellationToken token)
    {
        if (_isDisposed() || !item.TryMarkThumbnailRequested()) return;

        _ = BackgroundTaskTracker.Queue("folder-preview-thumbnail", async () =>
        {
            var acquired = false;
            try
            {
                await _thumbnailDecodeGate.WaitAsync(token).ConfigureAwait(false);
                acquired = true;

                token.ThrowIfCancellationRequested();
                var thumbnail = _loadThumbnail(item.Path, token);
                token.ThrowIfCancellationRequested();
                // Asked before the held check, which reads the start of the file.
                var onlineOnly = thumbnail is null && CloudFileState.IsOnlineOnly(item.Path);
                var heldType = thumbnail is null && !onlineOnly ? BackgroundDecodePolicy.GetHeldType(item.Path) : null;
                if (thumbnail is null && heldType is null && !onlineOnly)
                {
                    RecordThumbnailFailure(item, generation, token);
                    return;
                }

                _ = _uiDispatcher.InvokeAsync(() =>
                {
                    if (_isDisposed() || token.IsCancellationRequested || generation != _generation) return;
                    if (!Holds(item)) return;

                    ForgetThumbnailFailure(item);
                    if (thumbnail is not null)
                        item.Thumbnail = thumbnail;
                    else if (onlineOnly)
                        item.MarkOnlineOnly();
                    else
                        item.MarkThumbnailHeld(heldType!);
                });
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                RecordThumbnailFailure(item, generation, token);
                throw;
            }
            finally
            {
                if (acquired)
                    _thumbnailDecodeGate.Release();
            }
        }, token);
    }

    private void RecordThumbnailFailure(
        FolderPreviewItem item,
        int generation,
        CancellationToken token)
    {
        _ = _uiDispatcher.InvokeAsync(() =>
        {
            if (_isDisposed() || token.IsCancellationRequested || generation != _generation) return;
            if (!Holds(item)) return;

            if (!item.MarkThumbnailFailed()) return;
            _thumbnailFailureCount++;
            ThumbnailFailuresChanged?.Invoke(this, EventArgs.Empty);
        });
    }

    private void ForgetThumbnailFailure(FolderPreviewItem item)
    {
        if (!item.ThumbnailFailed) return;
        _thumbnailFailureCount--;
        ThumbnailFailuresChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ResetThumbnailFailures()
    {
        _thumbnailFailureCount = 0;
    }

    private static async Task DisposeSourceLaterAsync(CancellationTokenSource source)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        finally
        {
            source.Dispose();
        }
    }

    private static async Task DisposeGateLaterAsync(SemaphoreSlim gate)
    {
        try
        {
            // Let cancellation drain in-flight decoders before disposing the gate, so a thumbnail
            // decode still holding it does not Release() a disposed semaphore.
            await Task.Delay(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        }
        finally
        {
            gate.Dispose();
        }
    }

    private void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    public void Dispose()
    {
        _generation++;
        _previewCts.Cancel();
        _ = DisposeSourceLaterAsync(_previewCts);
        _ = DisposeGateLaterAsync(_thumbnailDecodeGate);
    }
}

public sealed class FolderPreviewItem : ObservableObject
{
    private ImageSource? _thumbnail;
    private bool _thumbnailRequested;
    private bool _thumbnailFailed;
    private string? _heldType;
    private bool _isOnlineOnly;
    private readonly int _position;
    private readonly int _count;
    private bool _isCurrent;

    public FolderPreviewItem(string path, string fileName, int position, int count, bool isCurrent, bool isRawJpegPair = false, bool isHeifPair = false)
    {
        Path = path;
        FileName = fileName;
        _position = position;
        _count = count;
        _isCurrent = isCurrent;
        IsRawJpegPair = isRawJpegPair;
        IsHeifPair = isRawJpegPair && isHeifPair;
    }

    public string Path { get; }
    public string FileName { get; }
    public string PositionText => Strings.Format(nameof(Strings.MainPositionFormat), _position, _count);

    /// <summary>The tile stands for a RAW file and a JPEG (or a HEIF) shown as one photo.</summary>
    public bool IsRawJpegPair { get; }

    /// <summary>The pair's other file is a HEIF, as recent cameras save beside the RAW (V140-283).</summary>
    public bool IsHeifPair { get; }

    /// <summary>The pair badge: "RAW+JPEG" or "RAW+HEIF".</summary>
    public string PairBadgeText => IsHeifPair ? Strings.MainUiRawHeifPairBadge : Strings.MainUiRawJpegPairBadge;

    /// <summary>What a screen reader calls the tile, such as "IMG_0412.jpg, 12 of 340".</summary>
    public string AccessibleName => Strings.Format(
        !IsRawJpegPair ? nameof(Strings.MainPreviewTileNameFormat)
            : IsHeifPair ? nameof(Strings.MainPreviewTileHeifPairNameFormat)
            : nameof(Strings.MainPreviewTilePairNameFormat),
        FileName,
        _position,
        _count);

    public override string ToString() => AccessibleName;

    public bool IsCurrent
    {
        get => _isCurrent;
        set => Set(ref _isCurrent, value);
    }

    public ImageSource? Thumbnail
    {
        get => _thumbnail;
        set
        {
            if (!Set(ref _thumbnail, value)) return;
            HeldType = null;
            IsOnlineOnly = false;
            ThumbnailFailed = false;
            Raise(nameof(HasThumbnail));
        }
    }

    public bool HasThumbnail => Thumbnail is not null;

    public bool ThumbnailFailed
    {
        get => _thumbnailFailed;
        private set
        {
            if (Set(ref _thumbnailFailed, value))
                Raise(nameof(StatusText));
        }
    }

    /// <summary>Type label such as "PDF" on a tile whose file isn't rendered until it's opened.</summary>
    public string? HeldType
    {
        get => _heldType;
        private set
        {
            if (!Set(ref _heldType, value)) return;
            Raise(nameof(IsHeld));
            Raise(nameof(StatusText));
        }
    }

    public bool IsHeld => HeldType is not null;

    /// <summary>The file is still in the cloud, so the tile shows a cloud mark until someone opens it.</summary>
    public bool IsOnlineOnly
    {
        get => _isOnlineOnly;
        private set
        {
            if (Set(ref _isOnlineOnly, value))
                Raise(nameof(StatusText));
        }
    }

    /// <summary>What a screen reader adds after the name when the tile has no picture.</summary>
    public string StatusText
        => ThumbnailFailed ? Strings.MainPreviewTileFailedStatus
            : IsOnlineOnly ? Strings.MainPreviewTileOnlineOnlyStatus
            : IsHeld ? string.Format(CultureInfo.CurrentCulture, Strings.MainPreviewTileHeldFormat, HeldType)
            : "";

    public bool TryMarkThumbnailRequested()
    {
        if (_thumbnailRequested || HasThumbnail) return false;
        _thumbnailRequested = true;
        return true;
    }

    public void MarkThumbnailHeld(string heldType)
    {
        ThumbnailFailed = false;
        HeldType = heldType;
    }

    /// <summary>
    /// The tile may ask again later: once the file has been opened it is on this PC and gets its
    /// picture like any other.
    /// </summary>
    public void MarkOnlineOnly()
    {
        _thumbnailRequested = false;
        ThumbnailFailed = false;
        IsOnlineOnly = true;
    }

    /// <summary>
    /// Returns false when the tile already showed the failure. A later request may try again: the
    /// cache skips the decode until the file changes.
    /// </summary>
    public bool MarkThumbnailFailed()
    {
        _thumbnailRequested = false;
        if (ThumbnailFailed) return false;
        ThumbnailFailed = true;
        return true;
    }
}
