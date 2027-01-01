using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <summary>
/// Scans a folder for image files, keeps a sorted list, and exposes prev/next with wrap-around.
/// Watches the folder so external file ops (delete, add, rename from elsewhere) stay reflected.
/// </summary>
public sealed class DirectoryNavigator : IDisposable
{
    private static readonly object ExtensionSync = new();
    private static volatile HashSet<string> _supportedExtensions = new(
        SupportedImageFormats.Extensions,
        StringComparer.OrdinalIgnoreCase);

    /// <summary>What a folder lists. Optional formats are added by swapping in a new set, so a scan never sees one change.</summary>
    public static IReadOnlySet<string> SupportedExtensions => _supportedExtensions;

    /// <summary>Lists or stops listing extensions an optional reader opens, such as the Lab Pack's slides.</summary>
    public static void IncludeExtensions(IEnumerable<string> extensions, bool include)
    {
        lock (ExtensionSync)
        {
            var next = new HashSet<string>(_supportedExtensions, StringComparer.OrdinalIgnoreCase);
            foreach (var extension in extensions)
            {
                if (include)
                    next.Add(extension);
                else if (!SupportedImageFormats.Extensions.Contains(extension))
                    next.Remove(extension);
            }

            _supportedExtensions = next;
        }
    }

    private const int MaxHistoryDepth = 50;

    private List<string> _files = new();
    private string? _folder;
    private FileSystemWatcher? _watcher;
    private DispatcherTimer? _watchDebounce;
    private DispatcherTimer? _watchRetry;
    private bool _reattachWatcher;
    private readonly Dispatcher _dispatcher;
    private readonly Func<string, IEnumerable<string>> _enumerateFiles;
    private readonly Func<string, FileSystemWatcher> _createWatcher;
    private readonly Func<string, bool> _folderExists;
    private readonly Action<string> _folderOpened;
    private static readonly TimeSpan MaxWatchRetryDelay = TimeSpan.FromMinutes(1);

    /// <summary>
    /// The folder on screen can't be read right now: its share dropped or its drive was unplugged.
    /// The last list stays, and the folder is tried again until it answers.
    /// </summary>
    public bool FolderUnreachable { get; private set; }

    /// <summary>The first wait before trying an unreachable folder again; it doubles up to a minute.</summary>
    internal TimeSpan WatchRetryDelay { get; set; } = TimeSpan.FromSeconds(2);
    private readonly ILogger _log = Log.For<DirectoryNavigator>();
    private readonly LinkedList<string> _backStack = new();
    private readonly LinkedList<string> _forwardStack = new();
    private bool _navigatingHistory;

    // Bumped by every read of the folder on the UI thread, so a background read that started
    // earlier is dropped instead of putting back a list the user has already moved past.
    private int _scanGeneration;
    private bool _disposed;

    // V140-184: the random order stays put while the folder is open and changes only when Random
    // is picked again. The fill reads capture dates and sizes for the photo-fact sorts.
    private int _shuffleSeed = System.Random.Shared.Next();
    private CancellationTokenSource? _factFill;

    private sealed record FolderScan(List<string> Files, Dictionary<string, string> Pairs, Dictionary<string, string> SeriesMembers);

    // With pairing on, a RAW file and a JPEG or HEIF that share a folder and a stem are one entry. The list
    // holds the file on screen, and this maps it to the other one.
    private Dictionary<string, string> _pairCompanions = new(StringComparer.OrdinalIgnoreCase);
    // Files of a DICOM whole-slide series that are left out of the list, each with the file listed for its slide.
    private Dictionary<string, string> _seriesMembers = new(StringComparer.OrdinalIgnoreCase);
    private static readonly string[] PairJpegExtensions = [".jpg", ".jpeg"];
    // Recent cameras save RAW+HEIF instead of RAW+JPEG (V140-283).
    private static readonly string[] PairHeifExtensions = [".heic", ".heif", ".hif"];

    public IReadOnlyList<string> Files => _files;
    public int Count => _files.Count;
    public int CurrentIndex { get; private set; } = -1;
    public string? CurrentPath => CurrentIndex >= 0 && CurrentIndex < _files.Count ? _files[CurrentIndex] : null;
    public string? Folder => _folder;
    public DirectorySortMode SortMode { get; private set; } = DirectorySortMode.NaturalName;
    public bool SiblingFolderAutoSwitch { get; set; }
    // RD-10: when set, prev/next stop at the first/last image instead of wrapping or switching
    // folders; the last such stop is flagged so the view model can show a nudge.
    public bool StopAtEnds { get; set; }
    public bool LastMoveStoppedAtEnd { get; private set; }
    public bool CanGoBack => _backStack.Count > 0;
    public bool CanGoForward => _forwardStack.Count > 0;
    public bool PairRawAndJpeg { get; private set; }

    public event EventHandler? ListChanged;

    /// <summary>
    /// A photo in the folder was written, or an .xmp sidecar beside one was written, made or
    /// removed (V140-313). The list stays the same; what a tile shows may not. Raised on the UI
    /// thread with the file's full path.
    /// </summary>
    public event EventHandler<string>? FileChanged;

    public DirectoryNavigator()
        : this(null)
    {
    }

    internal DirectoryNavigator(
        Func<string, IEnumerable<string>>? enumerateFiles,
        Func<string, FileSystemWatcher>? createWatcher = null,
        Func<string, bool>? folderExists = null,
        Action<string>? folderOpened = null)
    {
        // Captured so FSW event callbacks (raised on a ThreadPool thread) can marshal back.
        _dispatcher = Dispatcher.CurrentDispatcher;
        _enumerateFiles = enumerateFiles ?? DefaultEnumerateFiles;
        _createWatcher = createWatcher ?? (folder => new FileSystemWatcher(folder));
        _folderExists = folderExists ?? Directory.Exists;
        _folderOpened = folderOpened ?? CleanJpegTranLeftoversInBackground;
    }

    // A rotate or crop cut short by a crash leaves its temporary files beside the photo. They are
    // tidied on a worker thread, so opening the folder never waits on the disk for them.
    private static void CleanJpegTranLeftoversInBackground(string folder)
        => _ = Task.Run(() => JpegTranTransformService.CleanLeftovers(folder, new RecoveryCenterService(), DateTimeOffset.UtcNow));

    public static string? FirstSupportedImageInFolder(string folder)
    {
        if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder)) return null;

        try
        {
            var files = Directory
                .EnumerateFiles(folder, "*.*", SearchOption.TopDirectoryOnly)
                .Where(f => SupportedExtensions.Contains(Path.GetExtension(f)) && !FolderWalker.IsLeftover(f))
                .ToList();
            if (files.Count == 0) return null;

            files.Sort(CompareNaturalName);
            return files[0];
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or DirectoryNotFoundException or IOException or System.Security.SecurityException)
        {
            return null;
        }
    }

    public bool OpenExplicitList(IReadOnlyList<string> paths, int startIndex = 0)
        => paths is { Count: > 0 } && OpenCheckedList(ResolveExplicitList(paths), startIndex);

    /// <summary>
    /// The paths that are files Images opens, as full paths. One disk check each, so callers on
    /// the UI thread run it in the background and hand the result to <see cref="OpenCheckedList"/>.
    /// </summary>
    public static List<string> ResolveExplicitList(IReadOnlyList<string> paths)
    {
        var resolved = new List<string>(paths.Count);
        foreach (var p in paths)
        {
            try
            {
                var full = Path.GetFullPath(p);
                if (File.Exists(full) && SupportedExtensions.Contains(Path.GetExtension(full)))
                    resolved.Add(full);
            }
            catch
            {
            }
        }

        return resolved;
    }

    /// <summary>Opens a list whose files were already checked, without touching the disk.</summary>
    public bool OpenCheckedList(IReadOnlyList<string> paths, int startIndex = 0)
    {
        if (paths is null || paths.Count == 0) return false;
        var resolved = paths as List<string> ?? [.. paths];

        DetachWatcher();
        _folder = null;
        _files = resolved;
        _pairCompanions = new(StringComparer.OrdinalIgnoreCase);
        _seriesMembers = new(StringComparer.OrdinalIgnoreCase);
        CurrentIndex = Math.Clamp(startIndex, 0, _files.Count - 1);
        _backStack.Clear();
        _forwardStack.Clear();
        ListChanged?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>
    /// Load the folder containing <paramref name="path"/> and point CurrentIndex at it.
    /// </summary>
    public bool Open(string path)
    {
        LastMoveStoppedAtEnd = false;
        if (string.IsNullOrWhiteSpace(path)) return false;

        string full;
        try { full = Path.GetFullPath(path); }
        catch { return false; }
        if (!File.Exists(full)) return false;
        if (!SupportedExtensions.Contains(Path.GetExtension(full))) return false;

        var folder = Path.GetDirectoryName(full);
        if (string.IsNullOrEmpty(folder)) return false;

        // Explicit-list mode: the file list was set via OpenExplicitList (e.g., recursive folder
        // browse). If the target is already in the list, just move the index — never rescan a
        // single folder and destroy the cross-directory list. Exact-path only: the filename
        // fallback would match a same-named file from a different directory (camera names like
        // IMG_0001.jpg collide across folders) and silently show the wrong image.
        if (_folder is null && _files.Count > 0 && TrySetCurrentIndex(full, allowFileNameFallback: false))
            return true;

        // Short-circuit: if we're already watching this folder, move to the exact file. If the
        // file was created after the last scan, rescan once before declaring the open failed.
        if (_folder is not null && string.Equals(_folder, folder, StringComparison.OrdinalIgnoreCase))
        {
            if (TrySetCurrentIndex(full)) return true;
            var rescanned = Rescan(folder) && TrySetCurrentIndex(full);
            RaiseListChanged();
            return rescanned;
        }

        var previousPath = CurrentPath;
        var previousFolder = _folder;
        var previousFiles = _files;
        var previousPairs = _pairCompanions;
        var previousSeries = _seriesMembers;
        var previousIndex = CurrentIndex;

        if (!Rescan(folder) || !TrySetCurrentIndex(full))
        {
            _folder = previousFolder;
            _files = previousFiles;
            _pairCompanions = previousPairs;
            _seriesMembers = previousSeries;
            CurrentIndex = previousIndex;
            RaiseListChanged();
            return false;
        }

        RaiseListChanged();

        if (previousPath is not null && !_navigatingHistory)
        {
            PushBack(previousPath);
            _forwardStack.Clear();
        }

        AttachWatcher(folder);
        _folderOpened(folder);
        return true;
    }

    private bool TrySetCurrentIndex(string full, bool allowFileNameFallback = true)
    {
        var idx = _files.FindIndex(f => string.Equals(f, full, StringComparison.OrdinalIgnoreCase));
        if (idx < 0)
            idx = ShowPairMember(full);
        // A file of a whole-slide series that isn't listed opens the slide through the one that is.
        if (idx < 0 && _seriesMembers.TryGetValue(full, out var listed))
            idx = _files.FindIndex(f => string.Equals(f, listed, StringComparison.OrdinalIgnoreCase));
        if (idx < 0 && allowFileNameFallback)
        {
            // Fallback match on filename only — handles case where normalization differs on
            // comparison. Safe only for a single watched folder, where filenames are unique;
            // never in a cross-directory explicit list.
            var name = Path.GetFileName(full);
            idx = _files.FindIndex(f => string.Equals(Path.GetFileName(f), name, StringComparison.OrdinalIgnoreCase));
        }

        if (idx < 0) return false;
        CurrentIndex = idx;
        return true;
    }

    /// <summary>
    /// Force a rescan of the current folder; tries to preserve CurrentPath.
    /// </summary>
    public void Refresh()
    {
        if (_folder is null) return;
        var keep = CurrentPath;
        if (Rescan(_folder))
            RestoreCurrentPathOrClamp(keep);
        RaiseListChanged();
    }

    // Listeners read CurrentIndex and Files together, so every caller settles both before this.
    private void RaiseListChanged() => ListChanged?.Invoke(this, EventArgs.Empty);

    public bool MoveNext()
    {
        LastMoveStoppedAtEnd = false;
        if (_files.Count == 0) return false;

        if (CurrentIndex == _files.Count - 1)
        {
            // Stop takes precedence over sibling-folder auto-switch and wrap.
            if (StopAtEnds)
            {
                LastMoveStoppedAtEnd = true;
                return false;
            }

            if (SiblingFolderAutoSwitch)
            {
                var next = FindSiblingFolder(forward: true);
                if (next is not null)
                    return Open(next);
            }
        }

        CurrentIndex = (CurrentIndex + 1) % _files.Count;
        return true;
    }

    public bool MovePrevious()
    {
        LastMoveStoppedAtEnd = false;
        if (_files.Count == 0) return false;

        if (CurrentIndex == 0)
        {
            if (StopAtEnds)
            {
                LastMoveStoppedAtEnd = true;
                return false;
            }

            if (SiblingFolderAutoSwitch)
            {
                var prev = FindSiblingFolder(forward: false);
                if (prev is not null)
                {
                    if (!Open(prev)) return false;
                    CurrentIndex = _files.Count - 1;
                    return true;
                }
            }
        }

        CurrentIndex = (CurrentIndex - 1 + _files.Count) % _files.Count;
        return true;
    }

    public bool MoveFirst()
    {
        LastMoveStoppedAtEnd = false;
        if (_files.Count == 0) return false;
        CurrentIndex = 0;
        return true;
    }

    public bool MoveLast()
    {
        LastMoveStoppedAtEnd = false;
        if (_files.Count == 0) return false;
        CurrentIndex = _files.Count - 1;
        return true;
    }

    public bool MoveToIndex(int index)
    {
        LastMoveStoppedAtEnd = false;
        if (index < 0 || index >= _files.Count) return false;
        CurrentIndex = index;
        return true;
    }

    public bool GoBack()
    {
        return NavigateHistory(_backStack, _forwardStack);
    }

    public bool GoForward()
    {
        return NavigateHistory(_forwardStack, _backStack);
    }

    public IReadOnlyList<string> GetBackHistory() => [.. _backStack];
    public IReadOnlyList<string> GetForwardHistory() => [.. _forwardStack];

    private static void PushBounded(LinkedList<string> list, string path)
    {
        list.AddFirst(path);
        if (list.Count > MaxHistoryDepth)
            list.RemoveLast();
    }

    private void PushBack(string path) => PushBounded(_backStack, path);
    private void PushForward(string path) => PushBounded(_forwardStack, path);

    private bool NavigateHistory(LinkedList<string> source, LinkedList<string> destination)
    {
        var previous = CurrentPath;

        while (source.Count > 0)
        {
            var target = source.First!.Value;
            source.RemoveFirst();

            _navigatingHistory = true;
            try
            {
                if (!Open(target))
                    continue;
            }
            finally { _navigatingHistory = false; }

            if (previous is not null)
                PushBounded(destination, previous);
            return true;
        }

        return false;
    }

    /// <summary>Sorts a list the way the navigator would under <paramref name="mode"/>.</summary>
    public static void Sort(List<string> files, DirectorySortMode mode) => SortFiles(files, mode, 0);

    /// <param name="resortExplicitList">
    /// A list handed over as it is (dropped files, search results) keeps its own order until a
    /// sort is picked, so picking the mode the menu already shows still has to sort it.
    /// </param>
    public bool SetSortMode(DirectorySortMode mode, bool resortExplicitList = false)
    {
        var reshuffle = mode == DirectorySortMode.Random && SortMode == mode && _files.Count > 1;
        if (SortMode == mode && !reshuffle && !(resortExplicitList && _folder is null && _files.Count > 1)) return false;

        if (reshuffle)
            _shuffleSeed = System.Random.Shared.Next();
        SortMode = mode;
        var keep = CurrentPath;
        SortFiles(_files, SortMode, _shuffleSeed);
        RestoreCurrentPathOrClamp(keep);
        ListChanged?.Invoke(this, EventArgs.Empty);
        FillPhotoFacts();
        return true;
    }

    /// <summary>
    /// V140-184: reads the capture dates and sizes the date-taken and dimension sorts still lack, on
    /// a worker, and sorts again as they come in (at most every second and a half, then once at the
    /// end). The list is never held up for them: each file sorts by its stand-in until it's read.
    /// </summary>
    private void FillPhotoFacts()
    {
        _factFill?.Cancel();
        _factFill = null;
        if (_disposed || !DirectorySortModeInfo.ReadsPhotoFacts(SortMode))
            return;

        var missing = _files.Where(PhotoSortFacts.IsMissing).ToList();
        if (missing.Count == 0)
            return;

        var fill = new CancellationTokenSource();
        _factFill = fill;
        var mode = SortMode;
        _ = Task.Run(() =>
        {
            var sinceSort = System.Diagnostics.Stopwatch.StartNew();
            var read = 0;
            foreach (var chunk in missing.Chunk(100))
            {
                if (fill.IsCancellationRequested)
                    return;
                read += PhotoSortFacts.Fill(chunk, fill.Token);
                if (read > 0 && sinceSort.Elapsed > TimeSpan.FromSeconds(1.5))
                {
                    PostPhotoFactSort(fill, mode);
                    sinceSort.Restart();
                    read = 0;
                }
            }

            if (read > 0)
                PostPhotoFactSort(fill, mode);
        }, fill.Token);
    }

    private void PostPhotoFactSort(CancellationTokenSource fill, DirectorySortMode mode)
    {
        try
        {
            _dispatcher.BeginInvoke(new Action(() =>
            {
                if (fill.IsCancellationRequested || _disposed || SortMode != mode)
                    return;
                var keep = CurrentPath;
                SortFiles(_files, SortMode, _shuffleSeed);
                RestoreCurrentPathOrClamp(keep);
                RaiseListChanged();
            }), DispatcherPriority.Background);
        }
        catch (InvalidOperationException)
        {
            // Dispatcher is shutting down; nobody is left to show the list.
        }
    }

    public void UpdateCurrentPath(string newPath)
    {
        var currentPath = CurrentPath;
        if (currentPath is null) return;

        UpdateCurrentPath(currentPath, newPath);
    }

    /// <param name="newCompanionPath">Where the other file of a renamed or moved pair now is.</param>
    public void UpdateCurrentPath(string oldPath, string newPath, string? newCompanionPath = null)
    {
        if (_files.Count == 0) return;
        if (CurrentIndex >= _files.Count)
        {
            CurrentIndex = ClampIndex(CurrentIndex);
        }

        var fullPath = Path.GetFullPath(newPath);
        if (!File.Exists(fullPath))
            throw new FileNotFoundException("The renamed file no longer exists.", fullPath);
        if (!SupportedExtensions.Contains(Path.GetExtension(fullPath)))
            throw new InvalidOperationException("The renamed file extension is not supported by Images.");

        var oldFullPath = Path.GetFullPath(oldPath);
        var index = _files.FindIndex(path => string.Equals(path, oldFullPath, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
            throw new FileNotFoundException("The renamed source is no longer in the navigator list.", oldFullPath);

        if (_pairCompanions.Remove(_files[index], out var companion))
            _pairCompanions[fullPath] = newCompanionPath is null ? companion : Path.GetFullPath(newCompanionPath);
        _files[index] = fullPath;
    }

    /// <summary>Turns RAW+JPEG pairing on or off and rescans the open folder. True when it changed.</summary>
    public bool SetPairRawAndJpeg(bool enabled)
    {
        if (PairRawAndJpeg == enabled) return false;

        PairRawAndJpeg = enabled;
        Refresh();
        return true;
    }

    /// <summary>The other file of the pair <paramref name="path"/> is shown for, or null.</summary>
    public string? GetPairCompanion(string? path)
        => path is not null && _pairCompanions.TryGetValue(path, out var companion) ? companion : null;

    /// <summary>True when <paramref name="path"/> stands for a RAW file paired with a HEIF rather than a JPEG.</summary>
    public bool IsHeifPair(string? path)
        => GetPairCompanion(path) is { } companion && (IsPairHeif(path!) || IsPairHeif(companion));

    private static bool IsPairHeif(string file)
        => PairHeifExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Puts the other file of the current pair in its place in the list. Returns that file, or null
    /// when the current file isn't one of a pair.
    /// </summary>
    public string? SwitchPairMember()
    {
        if (GetPairCompanion(CurrentPath) is not { } companion) return null;

        SwapPairMember(CurrentIndex);
        return companion;
    }

    /// <summary>
    /// Pairs each RAW file with the JPEG, or failing that the HEIF, that shares its folder and stem,
    /// ignoring case. A stem with two RAW files or two such companions is left alone, since which
    /// two belong together can't be told. Returns each companion with its RAW file.
    /// </summary>
    internal static Dictionary<string, string> FindRawJpegPairs(IEnumerable<string> files)
    {
        var pairs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var groups = files.GroupBy(
            file => Path.Combine(Path.GetDirectoryName(file) ?? "", Path.GetFileNameWithoutExtension(file)),
            StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            var raws = group.Where(file => SupportedImageFormats.IsRawExtension(Path.GetExtension(file))).Take(2).ToList();
            var companions = group.Where(file => PairJpegExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase)).Take(2).ToList();
            if (companions.Count == 0)
                companions = group.Where(IsPairHeif).Take(2).ToList();
            if (raws.Count == 1 && companions.Count == 1)
                pairs[companions[0]] = raws[0];
        }

        return pairs;
    }

    // The JPEG or HEIF stays in the list and the RAW file goes, so a pair is shown by it first.
    private static Dictionary<string, string> CollapsePairs(List<string> files)
    {
        var pairs = FindRawJpegPairs(files);
        if (pairs.Count > 0)
        {
            var raws = new HashSet<string>(pairs.Values, StringComparer.OrdinalIgnoreCase);
            files.RemoveAll(raws.Contains);
        }

        return pairs;
    }

    // Shows path in the place of the pair it belongs to. Returns that place, or -1.
    private int ShowPairMember(string path)
    {
        var shown = _pairCompanions
            .FirstOrDefault(pair => string.Equals(pair.Value, path, StringComparison.OrdinalIgnoreCase))
            .Key;
        if (shown is null) return -1;

        var index = _files.FindIndex(f => string.Equals(f, shown, StringComparison.OrdinalIgnoreCase));
        if (index >= 0)
            SwapPairMember(index);
        return index;
    }

    private void SwapPairMember(int index)
    {
        var shown = _files[index];
        var companion = _pairCompanions[shown];
        _pairCompanions.Remove(shown);
        _pairCompanions[companion] = shown;
        _files[index] = companion;
    }

    public void RemoveCurrent()
    {
        if (CurrentIndex < 0) return;
        RemoveAt(CurrentIndex);
    }

    public bool RemovePath(string path)
    {
        if (_files.Count == 0 || string.IsNullOrWhiteSpace(path))
            return false;

        var fullPath = Path.GetFullPath(path);
        var index = _files.FindIndex(candidate => string.Equals(candidate, fullPath, StringComparison.OrdinalIgnoreCase));
        if (index < 0)
            return false;

        RemoveAt(index);
        return true;
    }

    private void RemoveAt(int index)
    {
        if (index < 0 || index >= _files.Count) return;
        _pairCompanions.Remove(_files[index]);
        _files.RemoveAt(index);
        if (_files.Count == 0) { CurrentIndex = -1; return; }
        if (CurrentIndex > index) CurrentIndex--;
        if (CurrentIndex >= _files.Count) CurrentIndex = _files.Count - 1;
    }

    /// <summary>
    /// Re-reads <paramref name="folder"/> without raising <see cref="ListChanged"/>; the caller
    /// places CurrentIndex and then raises it, so a listener never sees a stale index.
    /// </summary>
    private bool Rescan(string folder)
    {
        _folder = folder;
        _scanGeneration++;
        FolderUnreachable = false;
        ResetWatchRetry();
        return ApplyScan(Scan(folder, SortMode, PairRawAndJpeg));
    }

    // Not there, and the drive or share it was on doesn't answer either: unreachable, not emptied.
    private bool IsUnreachable(string folder)
    {
        if (_folderExists(folder))
            return false;
        var root = Path.GetPathRoot(folder);
        return string.IsNullOrEmpty(root) || !_folderExists(root);
    }

    /// <summary>
    /// Lists, sorts and pairs a folder without touching any state, so it can run on any thread.
    /// Null when the folder could not be read.
    /// </summary>
    private FolderScan? Scan(string folder, DirectorySortMode mode, bool pair)
    {
        if (!_folderExists(folder))
            return new FolderScan(new List<string>(), new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase));

        List<string> found;
        try
        {
            found = _enumerateFiles(folder)
                .Where(f => SupportedExtensions.Contains(Path.GetExtension(f)) && !FolderWalker.IsLeftover(f))
                .ToList();
        }
        // IO/permission races: disk disconnect mid-enumeration, ACL denial, or path going away
        // between the Exists() check and the enumerator. Leave the prior list intact; the caller
        // still signals ListChanged so the UI can re-evaluate (it may show "no image").
        catch (Exception ex) when (ex is UnauthorizedAccessException or DirectoryNotFoundException or IOException or System.Security.SecurityException)
        {
            return null;
        }

        SortFiles(found, mode, _shuffleSeed);
        // A DICOM whole-slide image is one file per zoom level; the slide is listed once.
        var series = WholeSlideService.Enabled
            ? DicomSlide.CollapseSeries(found)
            : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        return new FolderScan(found, pair ? CollapsePairs(found) : new(StringComparer.OrdinalIgnoreCase), series);
    }

    private bool ApplyScan(FolderScan? scan)
    {
        if (scan is null) return false;
        _files = scan.Files;
        _pairCompanions = scan.Pairs;
        _seriesMembers = scan.SeriesMembers;
        CurrentIndex = ClampIndex(CurrentIndex);
        FillPhotoFacts();
        return true;
    }

    /// <summary>
    /// Reads the folder on a worker thread after an outside change, so a big or networked folder
    /// never stalls the window. Only the swap of the finished list runs on the UI thread.
    /// </summary>
    private void RefreshInBackground()
    {
        if (_folder is null || _disposed) return;

        var folder = _folder;
        var mode = SortMode;
        var pair = PairRawAndJpeg;
        var generation = ++_scanGeneration;
        Task.Run(() => IsUnreachable(folder) ? null : Scan(folder, mode, pair)).ContinueWith(task =>
        {
            var scan = task.IsCompletedSuccessfully ? task.Result : null;
            if (task.Exception is { } failure)
                _log.LogWarning(failure.GetBaseException(), "Background rescan of {Folder} failed", folder);
            try
            {
                _dispatcher.BeginInvoke(new Action(() => ApplyBackgroundScan(folder, mode, pair, generation, scan)));
            }
            catch (InvalidOperationException)
            {
                // Dispatcher is shutting down; nobody is left to show the list.
            }
        }, TaskScheduler.Default);
    }

    private void ApplyBackgroundScan(string folder, DirectorySortMode mode, bool pair, int generation, FolderScan? scan)
    {
        if (_disposed || generation != _scanGeneration || !string.Equals(folder, _folder, StringComparison.OrdinalIgnoreCase))
            return;

        // The sort order or pairing changed while the folder was being read: read it again with the new ones.
        if (mode != SortMode || pair != PairRawAndJpeg)
        {
            RefreshInBackground();
            return;
        }

        // A folder that can't be read keeps its last list, so the picture stays up, and is tried
        // again until it answers.
        FolderUnreachable = scan is null;
        if (scan is null)
            ScheduleWatchRetry();
        else
            ResetWatchRetry();

        var keep = CurrentPath;
        if (ApplyScan(scan))
            RestoreCurrentPathOrClamp(keep);
        RaiseListChanged();
    }

    // Waits longer each time, up to a minute, so a share that stays down costs next to nothing.
    private void ScheduleWatchRetry()
    {
        if (_disposed)
            return;
        if (_watchRetry is null)
        {
            _watchRetry = new DispatcherTimer(DispatcherPriority.Background, _dispatcher) { Interval = WatchRetryDelay };
            _watchRetry.Tick += WatchRetry_Tick;
        }
        else if (_watchRetry.IsEnabled)
        {
            return;
        }
        else
        {
            _watchRetry.Interval = TimeSpan.FromTicks(Math.Min(_watchRetry.Interval.Ticks * 2, MaxWatchRetryDelay.Ticks));
        }

        _watchRetry.Start();
    }

    private void ResetWatchRetry()
    {
        if (_watchRetry is null)
            return;
        _watchRetry.Stop();
        _watchRetry.Interval = WatchRetryDelay;
    }

    private void WatchRetry_Tick(object? sender, EventArgs e)
    {
        _watchRetry?.Stop();
        if (_folder is null || _disposed)
            return;
        if (_watcher is null)
            AttachWatcher(_folder);
        RefreshInBackground();
    }

    private string? FindSiblingFolder(bool forward)
    {
        if (_folder is null) return null;

        try
        {
            var parent = Path.GetDirectoryName(_folder);
            if (string.IsNullOrEmpty(parent)) return null;

            var siblings = Directory
                .EnumerateDirectories(parent, "*", SearchOption.TopDirectoryOnly)
                .Where(d => string.Equals(d, _folder, StringComparison.OrdinalIgnoreCase) || !FolderWalker.IsSystemFolder(Path.GetFileName(d)))
                .OrderBy(d => d, StringComparer.OrdinalIgnoreCase)
                .ToList();

            var idx = siblings.FindIndex(d => string.Equals(d, _folder, StringComparison.OrdinalIgnoreCase));
            if (idx < 0) return null;

            for (var i = 1; i < siblings.Count; i++)
            {
                var candidateIdx = forward
                    ? (idx + i) % siblings.Count
                    : (idx - i + siblings.Count) % siblings.Count;

                var first = FirstSupportedImageInFolder(siblings[candidateIdx]);
                if (first is not null) return first;
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or DirectoryNotFoundException or IOException or System.Security.SecurityException)
        {
        }

        return null;
    }

    private static void SortFiles(List<string> files, DirectorySortMode mode, int shuffleSeed)
    {
        if (mode == DirectorySortMode.Random)
        {
            // The same seed deals the same order, so a refresh of the folder doesn't reshuffle it.
            var deal = new Dictionary<string, int>(files.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
                deal[file] = HashCode.Combine(shuffleSeed, StringComparer.OrdinalIgnoreCase.GetHashCode(file));
            files.Sort((a, b) => ThenByName(deal[a].CompareTo(deal[b]), a, b));
            return;
        }

        if (DirectorySortModeInfo.ReadsPhotoFacts(mode))
        {
            var keys = new Dictionary<string, long>(files.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
                keys[file] = PhotoFactKey(file, mode);
            var newestFirst = mode is not (DirectorySortMode.TakenOldest or DirectorySortMode.DateOldest);
            files.Sort((a, b) => ThenByName(newestFirst ? CompareDescending(keys[a], keys[b]) : CompareAscending(keys[a], keys[b]), a, b));
            return;
        }

        // Date/size modes read file metadata to compare. Doing that inside the comparator stats each
        // file O(log n) times (~60k stats for a 5000-file folder, seconds of stall on a network
        // share). Stat once up front (Schwartzian transform) and sort against the cached values.
        if (IsMetadataSortMode(mode))
        {
            var stats = new Dictionary<string, FileStat>(files.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var file in files)
                if (!stats.ContainsKey(file))
                    stats[file] = ReadFileStat(file);
            files.Sort((a, b) => CompareByMetadata(a, b, mode, stats));
            return;
        }

        files.Sort((a, b) => CompareByMode(a, b, mode));
    }

    /// <summary>
    /// The value a photo-fact sort compares. Until a file's capture date is read, the earlier of its
    /// created and modified dates stands in. Once read, a file with no capture date keeps that date
    /// in the Date sort, which is what Explorer's Date column (System.ItemDate) shows for it
    /// (V140-265), and counts as earlier than any capture date in the Date taken sort, where
    /// Explorer puts such files first going up and last going down, by name (V140-304). A size not
    /// known yet counts as smaller than any.
    /// </summary>
    private static long PhotoFactKey(string file, DirectorySortMode mode)
    {
        var known = PhotoSortFacts.TryGet(file, out var facts);
        return mode switch
        {
            DirectorySortMode.TakenNewest or DirectorySortMode.TakenOldest =>
                known ? facts.TakenUtc?.Ticks ?? long.MinValue : EarlierFileDate(file).Ticks,
            DirectorySortMode.DateNewest or DirectorySortMode.DateOldest =>
                (known ? facts.TakenUtc ?? facts.NameDateUtc : null)?.Ticks ?? EarlierFileDate(file).Ticks,
            DirectorySortMode.WidthLargest => known ? facts.Width : -1,
            DirectorySortMode.HeightLargest => known ? facts.Height : -1,
            _ => known ? facts.Pixels : -1
        };
    }

    private static DateTime EarlierFileDate(string file)
    {
        // V140-345: the date the photo-facts worker saw, so a re-sort every 1.5 s stats nothing.
        if (PhotoSortFacts.TryGetFileDate(file, out var seen))
            return seen;
        var stat = ReadFileStat(file);
        return stat.CreationUtc < stat.LastWriteUtc ? stat.CreationUtc : stat.LastWriteUtc;
    }

    private static bool IsMetadataSortMode(DirectorySortMode mode) => mode
        is DirectorySortMode.ModifiedNewest or DirectorySortMode.ModifiedOldest
        or DirectorySortMode.CreatedNewest or DirectorySortMode.CreatedOldest
        or DirectorySortMode.SizeLargest or DirectorySortMode.SizeSmallest;

    private readonly record struct FileStat(DateTime LastWriteUtc, DateTime CreationUtc, long Length);

    /// <summary>For tests: told of every file the sorts stat.</summary>
    internal static Action<string>? FileStatReadForTests { get; set; }

    private static FileStat ReadFileStat(string path)
    {
        FileStatReadForTests?.Invoke(path);
        try
        {
            var info = new FileInfo(path);
            // FileInfo caches its fields after the first stat, so this touches disk once per file.
            return new FileStat(info.LastWriteTimeUtc, info.CreationTimeUtc, info.Exists ? info.Length : -1);
        }
        catch
        {
            return new FileStat(DateTime.MinValue, DateTime.MinValue, -1);
        }
    }

    private static int CompareByMetadata(string a, string b, DirectorySortMode mode, IReadOnlyDictionary<string, FileStat> stats)
    {
        var sa = stats[a];
        var sb = stats[b];
        return mode switch
        {
            DirectorySortMode.ModifiedNewest => ThenByName(CompareDescending(sa.LastWriteUtc, sb.LastWriteUtc), a, b),
            DirectorySortMode.ModifiedOldest => ThenByName(CompareAscending(sa.LastWriteUtc, sb.LastWriteUtc), a, b),
            DirectorySortMode.CreatedNewest => ThenByName(CompareDescending(sa.CreationUtc, sb.CreationUtc), a, b),
            DirectorySortMode.CreatedOldest => ThenByName(CompareAscending(sa.CreationUtc, sb.CreationUtc), a, b),
            DirectorySortMode.SizeLargest => ThenByName(CompareDescending(sa.Length, sb.Length), a, b),
            DirectorySortMode.SizeSmallest => ThenByName(CompareAscending(sa.Length, sb.Length), a, b),
            _ => CompareNaturalName(a, b)
        };
    }

    private static IEnumerable<string> DefaultEnumerateFiles(string folder)
        => Directory.EnumerateFiles(folder, "*.*", SearchOption.TopDirectoryOnly);

    private static int CompareByMode(string a, string b, DirectorySortMode mode)
    {
        return mode switch
        {
            DirectorySortMode.ExplorerLike => CompareExplorerLikeName(a, b),
            DirectorySortMode.NameDescending => -CompareNaturalName(a, b),
            DirectorySortMode.ModifiedNewest => ThenByName(CompareDescending(GetLastWriteUtc(a), GetLastWriteUtc(b)), a, b),
            DirectorySortMode.ModifiedOldest => ThenByName(CompareAscending(GetLastWriteUtc(a), GetLastWriteUtc(b)), a, b),
            DirectorySortMode.CreatedNewest => ThenByName(CompareDescending(GetCreationUtc(a), GetCreationUtc(b)), a, b),
            DirectorySortMode.CreatedOldest => ThenByName(CompareAscending(GetCreationUtc(a), GetCreationUtc(b)), a, b),
            DirectorySortMode.SizeLargest => ThenByName(CompareDescending(GetLength(a), GetLength(b)), a, b),
            DirectorySortMode.SizeSmallest => ThenByName(CompareAscending(GetLength(a), GetLength(b)), a, b),
            DirectorySortMode.ExtensionThenName => ThenByName(
                StringComparer.OrdinalIgnoreCase.Compare(Path.GetExtension(a), Path.GetExtension(b)), a, b),
            _ => CompareNaturalName(a, b)
        };
    }

    private static int ThenByName(int primary, string a, string b)
    {
        return primary != 0 ? primary : CompareNaturalName(a, b);
    }

    private static int CompareAscending<T>(T a, T b)
        where T : IComparable<T>
    {
        return a.CompareTo(b);
    }

    private static int CompareDescending<T>(T a, T b)
        where T : IComparable<T>
    {
        return b.CompareTo(a);
    }

    private static DateTime GetLastWriteUtc(string path)
    {
        try { return File.GetLastWriteTimeUtc(path); }
        catch { return DateTime.MinValue; }
    }

    private static DateTime GetCreationUtc(string path)
    {
        try { return File.GetCreationTimeUtc(path); }
        catch { return DateTime.MinValue; }
    }

    private static long GetLength(string path)
    {
        try { return new FileInfo(path).Length; }
        catch { return -1; }
    }

    private void RestoreCurrentPathOrClamp(string? keep)
    {
        if (keep is not null)
        {
            var idx = _files.FindIndex(f => string.Equals(f, keep, StringComparison.OrdinalIgnoreCase));
            if (idx < 0)
                idx = ShowPairMember(keep);
            CurrentIndex = idx >= 0 ? idx : ClampIndex(CurrentIndex);
            return;
        }

        CurrentIndex = ClampIndex(CurrentIndex);
    }

    private int ClampIndex(int index)
    {
        if (_files.Count == 0) return -1;
        return Math.Clamp(index, 0, _files.Count - 1);
    }

    private void AttachWatcher(string folder)
    {
        DetachWatcher();
        try
        {
            _watcher = _createWatcher(folder);
            _watcher.IncludeSubdirectories = false;
            _watcher.NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite;
            // 64 KB is the documented ceiling; a large copy overflows the 8 KB default.
            _watcher.InternalBufferSize = 64 * 1024;
            _watcher.Created += OnFsEvent;
            _watcher.Deleted += OnFsEvent;
            _watcher.Renamed += OnFsEvent;
            _watcher.Changed += OnFsEvent;
            _watcher.Error += OnWatcherError;
            _watcher.EnableRaisingEvents = true;
        }
        // Network path vanished, path too long, permission denied — degrade to "no watcher,
        // user can still F5". Never let an FSW failure crash the viewer.
        catch (Exception ex) when (ex is ArgumentException or FileNotFoundException or System.Security.SecurityException or IOException)
        {
            _watcher = null;
        }
    }

    private void DetachWatcher()
    {
        if (_watcher is null) return;
        try
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Created -= OnFsEvent;
            _watcher.Deleted -= OnFsEvent;
            _watcher.Renamed -= OnFsEvent;
            _watcher.Changed -= OnFsEvent;
            _watcher.Error -= OnWatcherError;
            _watcher.Dispose();
        }
        catch { /* disposal best-effort */ }
        _watcher = null;
    }

    private void OnFsEvent(object sender, FileSystemEventArgs e)
    {
        ReportFileChange(e);

        // Filter early on the background thread — ignore non-image changes. A write to a file
        // already in the list leaves the list as it is.
        if (e.ChangeType == WatcherChangeTypes.Changed || !ShouldHandleFileSystemEvent(e)) return;

        // Debounce on the UI thread: FSW often fires a burst (create + several write events)
        // for a single file copy. One Refresh per quiet period is enough.
        ScheduleWatchRefresh(reattach: false);
    }

    // A buffer overflow during a big copy drops events, and a network folder that blinks stops
    // the watcher for good. Either way the list can't be trusted: rescan and watch again.
    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        _log.LogInformation(e.GetException(), "Folder watcher failed for {Folder}; rescanning and reattaching", _folder);
        ScheduleWatchRefresh(reattach: true);
    }

    private void ScheduleWatchRefresh(bool reattach)
    {
        try
        {
            _dispatcher.BeginInvoke(new Action(() =>
            {
                _reattachWatcher |= reattach;
                _watchDebounce ??= new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
                _watchDebounce.Tick -= WatchDebounce_Tick;
                _watchDebounce.Tick += WatchDebounce_Tick;
                _watchDebounce.Stop();
                _watchDebounce.Start();
            }));
        }
        catch (InvalidOperationException)
        {
            // Dispatcher is shutting down; ignore late file-system notifications.
        }
    }

    // V140-313: a rating written by another program lands in a sidecar, or in the photo itself.
    // Any change to an .xmp counts, since programs often save one by writing a copy and renaming it.
    private void ReportFileChange(FileSystemEventArgs e)
    {
        if (FileChanged is null) return;

        if (IsSidecarName(e.Name) ||
            (e.ChangeType is WatcherChangeTypes.Changed or WatcherChangeTypes.Renamed && HasSupportedExtension(e.Name)))
            RaiseFileChanged(e.FullPath);
        if (e is RenamedEventArgs renamed && IsSidecarName(renamed.OldName))
            RaiseFileChanged(renamed.OldFullPath);
    }

    // V140-363: a program rewriting a whole folder's sidecars sends thousands of events. They wait in
    // one set and reach the UI thread as one Background item, so they don't queue ahead of input.
    private readonly object _fileChangeLock = new();
    private HashSet<string>? _pendingFileChanges;

    private void RaiseFileChanged(string path)
    {
        lock (_fileChangeLock)
        {
            if (_pendingFileChanges is not null)
            {
                _pendingFileChanges.Add(path);
                return;
            }

            _pendingFileChanges = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { path };
        }

        try
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(DeliverFileChanges));
        }
        catch (InvalidOperationException)
        {
            // Dispatcher is shutting down; ignore late file-system notifications.
        }
    }

    private void DeliverFileChanges()
    {
        HashSet<string>? changed;
        lock (_fileChangeLock)
        {
            changed = _pendingFileChanges;
            _pendingFileChanges = null;
        }

        if (_disposed || changed is null) return;
        foreach (var path in changed)
            FileChanged?.Invoke(this, path);
    }

    private static bool IsSidecarName(string? name)
        => Path.GetExtension(name ?? string.Empty).Equals(".xmp", StringComparison.OrdinalIgnoreCase);

    private static bool HasSupportedExtension(string? name)
        => SupportedExtensions.Contains(Path.GetExtension(name ?? string.Empty));

    internal static bool ShouldHandleFileSystemEvent(FileSystemEventArgs e)
    {
        if (HasSupportedOrEmptyExtension(e.Name))
            return true;

        return e is RenamedEventArgs renamed && HasSupportedOrEmptyExtension(renamed.OldName);
    }

    private static bool HasSupportedOrEmptyExtension(string? name)
    {
        var ext = Path.GetExtension(name ?? string.Empty);
        return string.IsNullOrEmpty(ext) || SupportedExtensions.Contains(ext);
    }

    private void WatchDebounce_Tick(object? sender, EventArgs e)
    {
        _watchDebounce?.Stop();
        if (_reattachWatcher && _folder is not null)
        {
            _reattachWatcher = false;
            AttachWatcher(_folder);
        }
        RefreshInBackground();
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int StrCmpLogicalW(string a, string b);

    private static int CompareNaturalName(string a, string b)
    {
        var folders = CompareFolders(a, b);
        if (folders != 0)
            return folders;

        var result = CompareLogicalText(Path.GetFileName(a), Path.GetFileName(b));
        return result != 0
            ? result
            : StringComparer.OrdinalIgnoreCase.Compare(a, b);
    }

    // A list can span folders (a folder tree, dropped files). Name order keeps each folder's
    // files together, in the order Explorer lists the folders, instead of mixing them by name.
    // Inside one folder this is always 0.
    private static int CompareFolders(string a, string b)
    {
        var aFolder = Path.GetDirectoryName(a.AsSpan());
        var bFolder = Path.GetDirectoryName(b.AsSpan());
        return aFolder.Equals(bFolder, StringComparison.OrdinalIgnoreCase)
            ? 0
            : CompareLogicalText(aFolder.ToString(), bFolder.ToString());
    }

    // Read once: when policy turns off Explorer's numeric name order, "img10" comes before "img2".
    private static readonly bool ExplorerNumbersSortAsText = ExplorerViewOrderService.ReadNumbersSortAsText();

    private static int CompareExplorerLikeName(string a, string b)
    {
        var folders = CompareFolders(a, b);
        return folders != 0 ? folders : CompareExplorerLikeName(a, b, ExplorerNumbersSortAsText);
    }

    internal static int CompareExplorerLikeName(string a, string b, bool numbersAsText)
    {
        var aStem = Path.GetFileNameWithoutExtension(a);
        var bStem = Path.GetFileNameWithoutExtension(b);
        var name = numbersAsText
            ? StringComparer.CurrentCultureIgnoreCase.Compare(aStem, bStem)
            : CompareLogicalText(aStem, bStem);
        if (name != 0)
            return name;

        var extension = StringComparer.OrdinalIgnoreCase.Compare(Path.GetExtension(a), Path.GetExtension(b));
        return extension != 0
            ? extension
            : CompareNaturalName(a, b);
    }

    private static int CompareLogicalText(string? a, string? b)
        => StrCmpLogicalW(a ?? string.Empty, b ?? string.Empty);

    public void Dispose()
    {
        _disposed = true;
        _factFill?.Cancel();
        DetachWatcher();
        if (_watchRetry is not null)
        {
            _watchRetry.Stop();
            _watchRetry.Tick -= WatchRetry_Tick;
            _watchRetry = null;
        }
        if (_watchDebounce is not null)
        {
            _watchDebounce.Stop();
            _watchDebounce.Tick -= WatchDebounce_Tick;
            _watchDebounce = null;
        }
    }
}
