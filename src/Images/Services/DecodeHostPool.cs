using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Text;
using ImageMagick;
using Images.Localization;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace Images.Services;

/// <summary>A decode that failed in the child, or a child that crashed, ran out of memory or time.</summary>
public sealed class DecodeHostException(string message, Exception? inner = null, string? reason = null, string? kind = null) : Exception(message, inner)
{
    /// <summary>The decoder's own words, without the exception type the host put in front.</summary>
    public string Reason { get; } = reason ?? message;

    /// <summary>
    /// V140-354: the decoder turned the picture away for its size (an ImageMagick resource limit),
    /// not because it was damaged or the child stopped. Only that may go on to the slide host.
    /// </summary>
    public bool OverLimit { get; } = kind?.StartsWith("MagickResourceLimit", StringComparison.Ordinal) == true;

    /// <summary>Whether the child itself stopped (it crashed, was killed or ran out of time) instead of calling the file bad.</summary>
    public bool ChildStopped => InnerException is not null;
}

/// <summary>The picture needs a decoder that is missing or couldn't start safely.</summary>
public sealed class DecodeHostUnavailableException(string message, Exception inner, string? missingFile = null)
    : DecodeHostRefusedException(message, inner)
{
    public string? MissingFile { get; } = missingFile;
    public string Reason => InnerException?.Message ?? Message;
}

/// <summary>A startup failure, including a child that couldn't lower its integrity or didn't say hello.</summary>
public class DecodeHostRefusedException(string message, Exception inner) : IOException(message, inner)
{
    /// <summary>The refusal behind <paramref name="exception"/>, or null when a refusal didn't cause it.</summary>
    public static DecodeHostRefusedException? FindIn(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is DecodeHostRefusedException refused)
                return refused;
        }

        return null;
    }
}

/// <summary>
/// Decodes pictures in Images.DecodeHost.exe instead of in the viewer. Each child runs in its own job
/// object, which caps its memory, stops it from starting programs and ends it when the viewer
/// closes; it lowers itself to low integrity before reading anything. V140-273: it also runs in the
/// offline AppContainer (<see cref="OfflineSandbox"/>), with no network and none of the user's files
/// but the one the viewer opens and hands it for each request; only slides, which OpenSlide opens by
/// name, are read by a child outside it. A decode that takes longer
/// than the deadline is stopped by ending the child. A child serves request after request and is
/// replaced after a crash, a kill or a while without work.
/// </summary>
public sealed class DecodeHostPool : IDisposable
{
    public const string HostFileName = "Images.DecodeHost.exe";
    public const long DefaultMemoryLimitBytes = 3L * 1024 * 1024 * 1024;
    public const int MaxEdge = 8192;
    public static readonly TimeSpan DefaultDeadline = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How long a picture being opened may take: ImageMagick's own time limit and a little more, so
    /// a big document or panorama that opened inside the viewer still opens in the child.
    /// </summary>
    public static readonly TimeSpan ViewDeadline = TimeSpan.FromSeconds(MagickSecurityPolicy.TimeLimitSeconds + 10);
    private static readonly TimeSpan DefaultIdleLifetime = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan MinimumHelloDeadline = TimeSpan.FromSeconds(30);

    // Starting a child costs about 150 ms, which someone looking through a folder with pauses would
    // pay on every picture at the thumbnail pool's 30 seconds.
    private static readonly TimeSpan ViewIdleLifetime = TimeSpan.FromMinutes(10);

    internal static IReadOnlyList<string> RequiredFiles { get; } =
        [HostFileName, "Images.DecodeHost.dll", "Images.DecodeHost.runtimeconfig.json"];

    internal static bool AllowInProcessDecodeForTests { get; set; }
    private static readonly AsyncLocal<bool> RequireIsolation = new();

    internal static IDisposable RequireIsolationForTests()
    {
        var previous = RequireIsolation.Value;
        RequireIsolation.Value = true;
        return new RestoreIsolation(previous);
    }

    private sealed class RestoreIsolation(bool previous) : IDisposable
    {
        public void Dispose() => RequireIsolation.Value = previous;
    }

    // Only a test without a child may select a local reader. Check at read time, even for shared caches.
    internal static DecodeHostPool? RequireHost(DecodeHostPool? pool)
    {
        if (pool is not null || (!RequireIsolation.Value && AllowInProcessDecodeForTests))
            return pool;

        var file = MissingFile(AppContext.BaseDirectory) ?? HostFileName;
        var message = Strings.Format(nameof(Strings.DecodeHostMissingFileFormat), file);
        throw new DecodeHostUnavailableException(message, new FileNotFoundException(message, file), file);
    }

    private static readonly Lazy<string?> DefaultHostPath = new(() => FindHost(AppContext.BaseDirectory));
    private static readonly Lazy<DecodeHostPool?> DefaultPool = new(() => DefaultHostPath.Value is { } path ? new DecodeHostPool(path) : null);

    // Pictures being opened get their own children, so a folder's thumbnails never hold one up.
    private static readonly Lazy<DecodeHostPool?> ViewPool = new(() => DefaultHostPath.Value is { } path ? new DecodeHostPool(path, deadline: ViewDeadline, idleLifetime: ViewIdleLifetime) : null);

    /// <summary>How long a header ping may take; it reads a few bytes, so a slow one is stuck.</summary>
    public static readonly TimeSpan HeaderDeadline = TimeSpan.FromSeconds(15);

    // Pings get children of their own, so opening a picture never waits behind another's decode.
    private static readonly Lazy<DecodeHostPool?> HeaderPool = new(() => DefaultHostPath.Value is { } path ? new DecodeHostPool(path, deadline: HeaderDeadline, idleLifetime: ViewIdleLifetime) : null);

    // A tile pyramid can take minutes, so it gets one child to itself and holds up no picture being opened.
    private static readonly Lazy<DecodeHostPool?> PyramidPool = new(() => DefaultHostPath.Value is { } path ? new DecodeHostPool(path, maxHosts: 1, deadline: ViewDeadline) : null);

    // Limit full source reads to one picture at a time to bound their combined memory use.
    private static readonly Lazy<DecodeHostPool?> SourcePool = new(() => DefaultHostPath.Value is { } path ? new DecodeHostPool(path, maxHosts: 1, deadline: ViewDeadline) : null);
    private static int _workDirectorySwept;
    private static int _offlineWorkDirectorySwept;

    private readonly string _hostPath;
    private readonly long _memoryLimitBytes;
    private readonly TimeSpan _deadline;
    private readonly TimeSpan _idleLifetime;
    private readonly SemaphoreSlim _slots;
    private readonly object _sync = new();
    private readonly List<DecodeHostProcess> _idle = [];
    private readonly Timer _trimTimer;
    private readonly ILogger _log = Log.For<DecodeHostPool>();
    private bool _disposed;

    public DecodeHostPool(
        string hostPath,
        int maxHosts = 2,
        TimeSpan? deadline = null,
        long memoryLimitBytes = DefaultMemoryLimitBytes,
        TimeSpan? idleLifetime = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostPath);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxHosts, 1);
        _hostPath = Path.GetFullPath(hostPath);
        _memoryLimitBytes = memoryLimitBytes;
        _deadline = deadline ?? DefaultDeadline;
        _idleLifetime = idleLifetime ?? DefaultIdleLifetime;
        _slots = new SemaphoreSlim(maxHosts, maxHosts);
        _trimTimer = new Timer(_ => TrimIdle());
    }

    /// <summary>The pool for the decode host beside Images.exe, or null when it isn't there (a plain build).</summary>
    public static DecodeHostPool? Default => DefaultPool.Value;

    /// <summary>The pool that opens pictures for viewing, or null in a plain build.</summary>
    internal static DecodeHostPool? ViewDefault => ViewPool.Value;

    /// <summary>The children that run header pings and frame counts, or null in a plain build.</summary>
    internal static DecodeHostPool? HeaderDefault => HeaderPool.Value;

    /// <summary>The child that cuts tile pyramids, or null in a plain build.</summary>
    internal static DecodeHostPool? PyramidDefault => PyramidPool.Value;

    /// <summary>The child that reads full-resolution sources with their original depth and metadata.</summary>
    internal static DecodeHostPool? SourceDefault => SourcePool.Value;

    /// <summary>
    /// Starts the child that opens pictures ahead of the first one, so that open doesn't wait for a
    /// process to start. Does nothing in a plain build or when the child can't start.
    /// </summary>
    public static void WarmViewHost()
    {
        try
        {
            ViewDefault?.Warm();
            // The first picture is pinged before it's read, so its child starts now too.
            HeaderDefault?.Warm();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log.For<DecodeHostPool>().LogDebug(ex, "The decode host was not started ahead of the first picture.");
        }
    }

    internal void Warm()
    {
        lock (_sync)
        {
            if (_disposed || _idle.Count > 0)
                return;
        }

        if (!_slots.Wait(0))
            return;
        try
        {
            Return(StartHost(sandboxed: true));
        }
        finally
        {
            _slots.Release();
        }
    }

    internal int IdleHostCount
    {
        get
        {
            lock (_sync)
                return _idle.Count(host => host.IsUsable);
        }
    }

    /// <summary>The decode host this pool starts.</summary>
    internal string HostPath => _hostPath;

    /// <summary>What the host is started with: nothing for the decode host, a script for a stand-in in tests.</summary>
    internal IReadOnlyList<string> HostArguments { get; init; } = [];

    // A child gets this long to start and say hello, or its pool's deadline when that's longer; a
    // short deadline is for a decode, not for starting .NET on a busy PC.
    private TimeSpan HelloDeadline => _deadline > MinimumHelloDeadline ? _deadline : MinimumHelloDeadline;

    /// <summary>The folder the host runs from, where optional bundles such as Codecs\OpenSlide sit.</summary>
    public string HostDirectory => Path.GetDirectoryName(_hostPath) ?? AppContext.BaseDirectory;

    /// <summary>Raised with the child's process id once a request is on its way. For tests.</summary>
    internal event Action<int>? RequestSent;

    /// <summary>
    /// Decodes <paramref name="frame"/> of <paramref name="path"/>, shrunk so neither edge passes
    /// <paramref name="maxEdge"/>. A file the child can't open throws <see cref="IOException"/>
    /// or <see cref="UnauthorizedAccessException"/>, a picture it can't decode, or a child that
    /// stops, throws <see cref="DecodeHostException"/>. A <paramref name="background"/> read of a
    /// file <see cref="BackgroundDecodePolicy"/> holds is refused before any decoder sees it.
    /// </summary>
    public DecodedPixels Decode(string path, int maxEdge, int frame = 0, CancellationToken cancellationToken = default, ToneMapChoice toneMap = default, bool background = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEdge, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxEdge, MaxEdge);
        ArgumentOutOfRangeException.ThrowIfNegative(frame);

        return Send(new DecodeHostRequest(Path.GetFullPath(path), maxEdge, frame) { ToneMap = toneMap, Background = background }, cancellationToken).Pixels
            ?? throw new DecodeHostException(Strings.DecodeHostNoPixels);
    }

    /// <summary>
    /// Describes a whole-slide image with the OpenSlide Lab Pack: its vendor, full size and stored
    /// levels, as JSON. Fails like <see cref="Decode"/>, and with <see cref="DecodeHostException"/>
    /// naming <see cref="NotSupportedException"/> when OpenSlide doesn't recognize the file.
    /// </summary>
    public string ReadSlideInfo(string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return Send(DecodeHostRequest.ForSlideInfo(Path.GetFullPath(path)), cancellationToken).Text
            ?? throw new DecodeHostException(Strings.DecodeHostNoSlide);
    }

    /// <summary>
    /// Reads one region of a whole-slide image at its output size, as straight BGRA over white; with
    /// <paramref name="targetProfile"/>, converted to that ICC profile in the host.
    /// </summary>
    public DecodedPixels ReadSlideRegion(string path, SlideRegion region, byte[]? targetProfile = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentOutOfRangeException.ThrowIfLessThan(region.OutputWidth, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(region.OutputHeight, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(region.OutputWidth, MaxEdge);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(region.OutputHeight, MaxEdge);

        var pixels = Send(DecodeHostRequest.ForSlideRegion(Path.GetFullPath(path), region, targetProfile), cancellationToken).Pixels
            ?? throw new DecodeHostException(Strings.DecodeHostNoPixels);
        if (pixels.Width != region.OutputWidth || pixels.Height != region.OutputHeight)
            throw new DecodeHostException(Strings.Format(nameof(Strings.DecodeHostTileSizeMismatchFormat),
                pixels.Width, pixels.Height, region.OutputWidth, region.OutputHeight));
        return pixels;
    }

    /// <summary>
    /// One of a slide's associated images (label, macro, thumbnail) within <paramref name="maxEdge"/>,
    /// as straight BGRA over white, converted like <see cref="ReadSlideRegion"/>.
    /// </summary>
    public DecodedPixels ReadSlideAssociatedImage(string path, string name, int maxEdge, byte[]? targetProfile = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEdge, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxEdge, MaxEdge);
        return Send(DecodeHostRequest.ForSlideAssociated(Path.GetFullPath(path), name, maxEdge, targetProfile), cancellationToken).Pixels
            ?? throw new DecodeHostException(Strings.DecodeHostNoPixels);
    }

    /// <summary>
    /// Runs one of the viewer's reads (<see cref="ViewDecoder.Decode"/>) in the child. Fails like
    /// <see cref="Decode"/>; a read ImageMagick or Ghostscript refuses throws
    /// <see cref="DecodeHostException"/> with their words in <see cref="DecodeHostException.Reason"/>.
    /// </summary>
    internal ViewDecodeResult DecodeView(ViewDecodeRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var wire = request.Path is null ? request : request with { Path = Path.GetFullPath(request.Path) };
        return Send(DecodeHostRequest.ForView(wire), cancellationToken).View
            ?? throw new DecodeHostException(Strings.DecodeHostNoPicture);
    }

    internal DecodeHostReply ReadArchive(string path, DecodeHostRequestKind kind, int pageIndex, string? password)
        => Send(new DecodeHostRequest(Path.GetFullPath(path), 0, pageIndex) { Kind = kind, Password = password }, default);

    internal void ReadHeaders(BrowseFile[] files, Action<BrowseFacts> onHeader, CancellationToken cancellationToken)
        => Send(new DecodeHostRequest("", 0, 0) { Kind = DecodeHostRequestKind.Headers, Files = files },
            cancellationToken, onHeader);

    /// <summary>
    /// V140-252: reads a whole picture in the child the way <see cref="BatchProcessorService.ReadSource"/>
    /// reads it here, depth, colours and metadata included. A <paramref name="background"/> read of a
    /// file <see cref="BackgroundDecodePolicy"/> holds is refused before any decoder sees it. Fails
    /// like <see cref="Decode"/>.
    /// </summary>
    internal MagickImage ReadSource(string path, bool background, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        return ReadSourceReply(DecodeHostRequest.ForSource(Path.GetFullPath(path), background), cancellationToken);
    }

    internal MagickImage ReadRawForDevelop(string path, RawWhiteBalance whiteBalance)
    {
        var request = DecodeHostRequest.ForSource(Path.GetFullPath(path), background: false);
        var kind = whiteBalance == RawWhiteBalance.Auto ? DecodeHostRequestKind.RawAuto : DecodeHostRequestKind.RawAsShot;
        return ReadSourceReply(request with { Kind = kind }, CancellationToken.None);
    }

    private MagickImage ReadSourceReply(DecodeHostRequest request, CancellationToken cancellationToken)
    {
        var source = Send(request, cancellationToken).Source
            ?? throw new DecodeHostException(Strings.DecodeHostNoPicture);

        // Only ImageMagick's own format is read back, so a child that misbehaves reaches no other decoder.
        CodecRuntime.Configure();
        var image = new MagickImage();
        try
        {
            image.Read(source.Miff, new MagickReadSettings { Format = MagickFormat.Miff });
            image.Format = source.Format;
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    /// <summary>
    /// V140-139: cuts a picture too large to open whole into its tile pyramid in the child. The
    /// child sends the layout and then each tile's pixels as it cuts them, and
    /// <paramref name="onTile"/> writes them, so the viewer never holds the whole picture. Returns
    /// the tile count. Fails like <see cref="Decode"/>, and a child stopped part way throws
    /// <see cref="DecodeHostException"/>.
    /// </summary>
    internal int CutPyramid(
        string path,
        int pageIndex,
        int tileSize,
        int overlap,
        ToneMapChoice toneMap,
        Action<PyramidLayout> onLayout,
        Action<TileKey, DecodedPixels> onTile,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentOutOfRangeException.ThrowIfLessThan(tileSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(tileSize, MaxEdge);
        ArgumentOutOfRangeException.ThrowIfNegative(overlap);
        ObjectDisposedException.ThrowIf(_disposed, this);

        _slots.Wait(cancellationToken);
        DecodeHostProcess? host = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            host = TakeIdle(sandboxed: true) ?? StartHost(sandboxed: true);
            var request = DecodeHostRequest.ForPyramid(Path.GetFullPath(path), pageIndex, tileSize, overlap, toneMap);
            return host.SendPyramid(request, _deadline, RequestSent, onLayout, onTile, cancellationToken);
        }
        finally
        {
            if (host is not null)
                Return(host);
            _slots.Release();
        }
    }

    private DecodeHostReply Send(DecodeHostRequest request, CancellationToken cancellationToken, Action<BrowseFacts>? onHeader = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        _slots.Wait(cancellationToken);
        DecodeHostProcess? host = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sandboxed = !request.OpensByName;
            host = TakeIdle(sandboxed) ?? StartHost(sandboxed);
            return host.Send(request, _deadline, RequestSent, onHeader, cancellationToken);
        }
        finally
        {
            if (host is not null)
                Return(host);
            _slots.Release();
        }
    }

    public void Dispose()
    {
        List<DecodeHostProcess> idle;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            idle = [.. _idle];
            _idle.Clear();
        }

        _trimTimer.Dispose();
        foreach (var host in idle)
            host.Dispose();
    }

    private static string? MissingFile(string directory)
        => RequiredFiles.FirstOrDefault(file => !File.Exists(Path.Combine(directory, file)));

    internal static string? FindHost(string directory)
    {
        if (MissingFile(directory) is not { } missing)
            return Path.Combine(directory, HostFileName);

        Log.For<DecodeHostPool>().LogWarning("{File} is missing. The picture decoder is unavailable.", missing);
        return null;
    }

    internal static string ProbeSandbox(string directory)
    {
        // Bound setup too, including Windows calls made before the hello timer starts.
        try
        {
            return Task.Run(() =>
            {
                using var host = DecodeHostProcess.Start(Path.Combine(directory, HostFileName), [],
                    DefaultMemoryLimitBytes, null, TimeSpan.FromSeconds(3), sandboxed: true, Log.For<DecodeHostPool>());
                return Strings.DecodeHostSandboxStarted;
            }).WaitAsync(TimeSpan.FromSeconds(4)).GetAwaiter().GetResult();
        }
        catch (DecodeHostRefusedException ex)
        {
            return ex.Message;
        }
        catch (TimeoutException)
        {
            return Strings.DecodeHostSandboxTimeout;
        }
    }

    private DecodeHostProcess StartHost(bool sandboxed)
        => DecodeHostProcess.Start(_hostPath, HostArguments, _memoryLimitBytes, null, HelloDeadline, sandboxed, _log);

    private DecodeHostProcess? TakeIdle(bool sandboxed)
    {
        lock (_sync)
        {
            for (var index = _idle.Count - 1; index >= 0; index--)
            {
                var host = _idle[index];
                if (host.IsUsable && host.Sandboxed != sandboxed)
                    continue;
                _idle.RemoveAt(index);
                if (host.IsUsable)
                    return host;
                host.Dispose();
            }
        }

        return null;
    }

    private void Return(DecodeHostProcess host)
    {
        lock (_sync)
        {
            if (!_disposed && host.IsUsable)
            {
                _idle.Add(host);
                _trimTimer.Change(_idleLifetime, Timeout.InfiniteTimeSpan);
                return;
            }
        }

        host.Dispose();
    }

    private void TrimIdle()
    {
        var expired = new List<DecodeHostProcess>();
        lock (_sync)
        {
            var cutoff = DateTime.UtcNow - _idleLifetime;
            expired.AddRange(_idle.Where(host => host.LastUsedUtc <= cutoff || !host.IsUsable));
            _idle.RemoveAll(expired.Contains);
            if (!_disposed && _idle.Count > 0)
                _trimTimer.Change(_idleLifetime, Timeout.InfiniteTimeSpan);
        }

        foreach (var host in expired)
            host.Dispose();
    }

    /// <summary>
    /// A folder a low-integrity child can write to, for ImageMagick's temporary files. Under
    /// %LOCALAPPDATA%Low, which Windows labels low integrity for exactly this. A child in the container
    /// gets a folder of its own (V140-273): the container is let into it by name, and Windows then
    /// refuses that folder to a low-integrity child outside the container, such as the Explorer
    /// thumbnail decoder, which shares the other one.
    /// </summary>
    internal static string WorkDirectory(bool sandboxed)
    {
        var localLow = TryGetLocalAppDataLow() ?? Path.GetTempPath();
        var path = Path.Combine(localLow, "Images", sandboxed ? "DecodeHostOffline" : "DecodeHost");
        Directory.CreateDirectory(path);
        if (Interlocked.Exchange(ref sandboxed ? ref _offlineWorkDirectorySwept : ref _workDirectorySwept, 1) == 0)
        {
            // The folder and LocalLow\Images above it, which any low-integrity program can change.
            DeleteLeftovers(path, foldersChecked: 2);
            // In the container, Windows sends the child's TEMP to the container's own folder, so
            // ImageMagick's configuration files from every ended child pile up there instead.
            // Temp, AC and the container's folder, the ones the container can write to.
            if (sandboxed && ContainerTempFolder() is { } containerTemp)
                DeleteLeftovers(containerTemp, foldersChecked: 3);
        }
        return path;
    }

    private static string? ContainerTempFolder()
    {
        try
        {
            return OfflineSandbox.DecodeHost.TempFolder() is { } folder && Directory.Exists(folder) ? folder : null;
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    // A child that was ended can't delete its ImageMagick configuration and temporary files. A child
    // can swap <paramref name="path"/> or a folder above it for a junction to somewhere else, whose old
    // files this would then delete, so a junction in the last <paramref name="foldersChecked"/> folders
    // of the path stops the sweep.
    internal static void DeleteLeftovers(string path, int foldersChecked = 1)
    {
        var cutoff = DateTime.UtcNow - TimeSpan.FromDays(1);
        try
        {
            var folder = new DirectoryInfo(path);
            var checking = folder;
            for (var level = 0; level < foldersChecked && checking is not null; level++, checking = checking.Parent)
            {
                if (!checking.Exists || (checking.Attributes & FileAttributes.ReparsePoint) != 0)
                    return;
            }

            foreach (var entry in folder.EnumerateFileSystemInfos())
            {
                try
                {
                    if (entry.LastWriteTimeUtc >= cutoff) continue;
                    if (entry is DirectoryInfo directory)
                        directory.Delete(recursive: true);
                    else
                        entry.Delete();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // In use by a running child, or already gone.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Leftovers are harmless; the next start tries again.
        }
    }

    private static string? TryGetLocalAppDataLow()
    {
        var localAppDataLow = new Guid("A520A1A4-1780-4FF6-BD18-167343C5AF16");
        if (SHGetKnownFolderPath(localAppDataLow, 0, IntPtr.Zero, out var pointer) != 0)
            return null;

        try
        {
            return Marshal.PtrToStringUni(pointer);
        }
        finally
        {
            Marshal.FreeCoTaskMem(pointer);
        }
    }

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(
        [MarshalAs(UnmanagedType.LPStruct)] Guid folderId,
        uint flags,
        IntPtr token,
        out IntPtr path);
}

/// <summary>One running Images.DecodeHost.exe.</summary>
internal sealed class DecodeHostProcess : IDisposable
{
    private readonly JobProcess _child;
    private readonly Process _process;
    private readonly ChildProcessJob _job;
    private readonly BinaryWriter _writer;
    private readonly BinaryReader _reader;
    private readonly StringBuilder _lastError = new();
    private bool _broken;

    private DecodeHostProcess(JobProcess child, ChildProcessJob job, bool sandboxed)
    {
        _child = child;
        _process = child.Process;
        _job = job;
        Sandboxed = sandboxed;
        _writer = new BinaryWriter(child.StandardInput.BaseStream, Encoding.UTF8, leaveOpen: true);
        _reader = new BinaryReader(child.StandardOutput.BaseStream, Encoding.UTF8, leaveOpen: true);
        LastUsedUtc = DateTime.UtcNow;
    }

    public int ProcessId => _process.Id;

    public DateTime LastUsedUtc { get; private set; }

    public bool IsUsable => !_broken && !HasExited();

    /// <summary>Whether the child runs in the offline AppContainer; a slide's child doesn't.</summary>
    public bool Sandboxed { get; }

    /// <param name="helloDeadline">How long the child may take to start and say hello.</param>
    /// <param name="sandboxed">Start it in the offline AppContainer (V140-273).</param>
    public static DecodeHostProcess Start(
        string hostPath,
        IReadOnlyList<string> arguments,
        long memoryLimitBytes,
        string? workDirectory,
        TimeSpan helloDeadline,
        bool sandboxed,
        ILogger log)
    {
        ChildProcessJob? job = null;
        JobProcess? child = null;
        try
        {
            workDirectory ??= DecodeHostPool.WorkDirectory(sandboxed);
            var start = new ProcessStartInfo(hostPath)
            {
                UseShellExecute = false,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                // Its own empty folder, so a relative reference inside a file finds nothing.
                WorkingDirectory = workDirectory,
            };
            start.Environment["TEMP"] = workDirectory;
            start.Environment["TMP"] = workDirectory;
            start.Environment["IMAGES_DATA_ROOT"] = workDirectory;
            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);

            if (sandboxed)
            {
                // The container reads its own folder, without the Data folder a portable copy keeps
                // there, and changes its work folder. No folder of the user's is opened to it.
                OfflineSandbox.AllowProgramFolder(hostPath, AppStorage.PortableDataFolderName, FileSystemRights.ReadAndExecute);
                OfflineSandbox.DecodeHost.Allow(workDirectory, FileSystemRights.Modify);
                // The one folder of the user's it may read: a Ghostscript they pointed Images at (V140-324).
                if (CodecRuntime.GhostscriptFolderToOpen() is { } ghostscript &&
                    !OfflineSandbox.DecodeHost.Allow(ghostscript, FileSystemRights.ReadAndExecute))
                {
                    log.LogWarning(
                        "decode-host: Windows wouldn't let the decoder read IMAGES_GHOSTSCRIPT_DIR {Folder}, so document previews use another Ghostscript or none",
                        ghostscript);
                }
            }

            job = ChildProcessJob.Create(memoryLimitBytes, sandboxed ? OfflineSandbox.DecodeHost : null);
            child = job.Start(start);
        }
        catch (Exception ex)
        {
            TryKill(child?.Process);
            child?.Dispose();
            job?.Dispose();
            // Something about this PC, not the file, so the file isn't marked as undecodable.
            var reason = sandboxed ? Strings.DecodeHostSandboxStartFailed : Strings.DecodeHostStartFailed;
            throw new DecodeHostUnavailableException($"{reason}: {ex.Message}", ex);
        }

        try
        {
            var host = new DecodeHostProcess(child, job, sandboxed);
            child.PumpErrorLines(line => host.RememberError(line, log));
            host.WaitForHello(helloDeadline, log);
            return host;
        }
        catch (Exception ex)
        {
            TryKill(child.Process);
            child.Dispose();
            job.Dispose();
            // V140-300: the child ran and turned the work down, so nothing may read the file here instead.
            throw new DecodeHostRefusedException(Strings.Format(nameof(Strings.DecodeHostStartRefusedFormat), ex.Message), ex);
        }
    }

    /// <summary>
    /// V140-139: sends a pyramid request and reads the tiles as they come. The deadline starts again
    /// with every tile, so a long build keeps going while tiles arrive and a child that stalls is
    /// stopped. A cancel stops the child too, since it would otherwise go on cutting.
    /// </summary>
    public int SendPyramid(
        DecodeHostRequest request,
        TimeSpan deadline,
        Action<int>? requestSent,
        Action<PyramidLayout> onLayout,
        Action<TileKey, DecodedPixels> onTile,
        CancellationToken cancellationToken)
    {
        const int running = 0, answered = 1, late = 2;
        var state = running;
        var canceled = false;
        Exception? ownError = null;
        PyramidReply reply;
        using var file = OpenForChild(request);
        using (var timer = new Timer(_ =>
               {
                   if (Interlocked.CompareExchange(ref state, late, running) == running)
                       TryKill(_process);
               }))
        using (cancellationToken.Register(() =>
               {
                   canceled = true;
                   TryKill(_process);
               }))
        {
            try
            {
                timer.Change(deadline, Timeout.InfiniteTimeSpan);
                DecodeHostProtocol.WriteRequest(_writer, HandOver(request, file));
                requestSent?.Invoke(ProcessId);
                reply = DecodeHostProtocol.ReadPyramid(
                    _reader,
                    request.MaxSize,
                    request.Overlap,
                    layout =>
                    {
                        try { onLayout(layout); }
                        catch (Exception own) { ownError = own; throw; }
                    },
                    (key, pixels) =>
                    {
                        try { onTile(key, pixels); }
                        catch (Exception own) { ownError = own; throw; }
                        timer.Change(deadline, Timeout.InfiniteTimeSpan);
                    });
            }
            catch (Exception ex)
            {
                // Anything that stops the read part way, the viewer's own write of a tile too, leaves
                // the child mid-reply, so it's never used again. The viewer's own failure (a full
                // disk) goes up as it is, never as the decoder's.
                _broken = true;
                TryKill(_process);
                cancellationToken.ThrowIfCancellationRequested();
                if (canceled)
                    throw new OperationCanceledException(cancellationToken);
                if (ReferenceEquals(ex, ownError))
                    throw;
                if (IsUnreadableReply(ex))
                    throw new DecodeHostException(UnreadableReply, ex);
                if (ex is not (IOException or ObjectDisposedException or InvalidDataException))
                    throw;
                var timedOut = Interlocked.Exchange(ref state, answered) == late;
                throw new DecodeHostException(DescribeStop(timedOut, deadline), ex);
            }
        }

        LastUsedUtc = DateTime.UtcNow;
        if (Interlocked.CompareExchange(ref state, answered, running) == late)
            _broken = true;
        if (reply.ErrorKind is null)
            return reply.Tiles;

        throw reply.ErrorKind switch
        {
            nameof(UnauthorizedAccessException) => new UnauthorizedAccessException(reply.ErrorMessage),
            nameof(IOException) or nameof(FileNotFoundException) or nameof(DirectoryNotFoundException) or
                nameof(PathTooLongException) => new IOException(reply.ErrorMessage),
            _ => new DecodeHostException($"{reply.ErrorKind}: {reply.ErrorMessage}", reason: reply.ErrorMessage, kind: reply.ErrorKind),
        };
    }

    public DecodeHostReply Send(DecodeHostRequest request, TimeSpan deadline, Action<int>? requestSent,
        Action<BrowseFacts>? onHeader = null, CancellationToken cancellationToken = default)
    {
        const int running = 0, answered = 1, late = 2;
        var state = running;
        DecodeHostReply reply;
        using var file = OpenForChild(request);
        // Whichever comes first, the reply or the deadline, decides: a reply that arrives as the
        // deadline passes is used, and a child ended for being late is never used again.
        using (var timer = new Timer(_ =>
               {
                   if (Interlocked.CompareExchange(ref state, late, running) == running)
                       TryKill(_process);
               }))
        {
            try
            {
                timer.Change(deadline, Timeout.InfiniteTimeSpan);
                var wire = request.Files is { } files
                    ? request with { Files = files.Select(HandOverFile).ToArray() }
                    : HandOver(request, file);
                DecodeHostProtocol.WriteRequest(_writer, wire);
                requestSent?.Invoke(ProcessId);
                reply = DecodeHostProtocol.ReadReply(_reader, request.MaxSize, request.Files, onHeader is null ? null : facts =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    onHeader(facts);
                    timer.Change(deadline, Timeout.InfiniteTimeSpan);
                }, request.Kind);
            }
            catch (Exception ex)
            {
                // V140-272: whatever stops the read, a reply that makes no sense too, leaves the
                // child out of step with the next request, so it's never used again.
                _broken = true;
                var timedOut = Interlocked.Exchange(ref state, answered) == late;
                TryKill(_process);
                // EndOfStreamException is an IOException: the child closed its end, most likely by dying.
                if (ex is IOException or ObjectDisposedException or InvalidDataException)
                    throw new DecodeHostException(DescribeStop(timedOut, deadline), ex);
                if (IsUnreadableReply(ex))
                    throw new DecodeHostException(UnreadableReply, ex);
                throw;
            }
        }

        LastUsedUtc = DateTime.UtcNow;
        if (Interlocked.CompareExchange(ref state, answered, running) == late)
            _broken = true;
        if (reply.ErrorKind is null)
            return reply;

        if (request.Kind.IsArchive())
        {
            if (reply.ArchiveBudget is { } budget)
                throw new ArchiveBudgetExceededException(budget, reply.ErrorMessage!);
            if (reply.ErrorKind == nameof(ArchiveBookService.ArchivePasswordRequiredException))
                throw new ArchiveBookService.ArchivePasswordRequiredException(reply.ErrorMessage!);
            if (reply.ErrorKind == nameof(InvalidOperationException))
                throw new InvalidOperationException(reply.ErrorMessage);
        }

        // A file that can't be opened right now may open later, so it isn't a decode failure.
        throw reply.ErrorKind switch
        {
            nameof(UnauthorizedAccessException) => new UnauthorizedAccessException(reply.ErrorMessage),
            nameof(IOException) or nameof(FileNotFoundException) or nameof(DirectoryNotFoundException) or
                nameof(PathTooLongException) => new IOException(reply.ErrorMessage),
            _ => new DecodeHostException($"{reply.ErrorKind}: {reply.ErrorMessage}", reason: reply.ErrorMessage, kind: reply.ErrorKind),
        };
    }

    public void Dispose()
    {
        _broken = true;
        try
        {
            // Closing its input ends the child's loop; the job ends it if it doesn't stop.
            _child.StandardInput.Close();
            _process.WaitForExit(500);
        }
        catch
        {
            // It may already be gone.
        }

        _job.Dispose();
        _child.Dispose();
    }

    /// <summary>
    /// V140-273: the request's file, opened here for reading. A child in the offline AppContainer
    /// can't open the user's files by name. A file that can't be opened fails here as it did in the
    /// child, with an <see cref="IOException"/> or <see cref="UnauthorizedAccessException"/>, and the
    /// child stays up.
    /// </summary>
    private static SafeFileHandle? OpenForChild(DecodeHostRequest request)
    {
        if (request.OpensByName || string.IsNullOrEmpty(request.Path))
            return null;

        try
        {
            return File.OpenHandle(request.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        }
        catch (IOException ex)
        {
            throw new IOException(ex.Message, ex);
        }
    }

    // As with a single picture, duplicate only a read handle into the sandbox. One locked,
    // missing or online-only file leaves a hole in the batch, never a path to open in the child.
    private BrowseFile HandOverFile(BrowseFile file)
    {
        try
        {
            var path = Path.GetFullPath(file.Path);
            if (!CloudFileState.IsOnlineOnly(path))
            {
                var request = new DecodeHostRequest(path, 0, 0);
                using var handle = OpenForChild(request);
                return file with { Path = path, FileHandle = HandOver(request, handle).FileHandle };
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or System.Security.SecurityException)
        {
            // The child returns an unreadable result for this slot.
        }
        return file with { FileHandle = 0 };
    }

    // Reading the file and its size, nothing more: no writing, no access list, no attributes to change.
    private const uint ReadOnlyFileAccess = 0x0001 | 0x0080 | 0x00100000;

    /// <summary>The request with a read-only copy of <paramref name="file"/> put into the child.</summary>
    private DecodeHostRequest HandOver(DecodeHostRequest request, SafeFileHandle? file)
    {
        if (file is null)
            return request;
        if (!DuplicateHandle(GetCurrentProcess(), file, _process.SafeHandle, out var copy, ReadOnlyFileAccess, false, 0))
            throw new IOException(Strings.Format(nameof(Strings.DecodeHostFileTransferFailedFormat),
                new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()).Message));
        return request with { FileHandle = (long)copy };
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DuplicateHandle(
        IntPtr sourceProcess, SafeFileHandle source, SafeProcessHandle targetProcess, out IntPtr target, uint access, bool inherit, uint options);

    private static string UnreadableReply => Strings.DecodeHostUnreadableReply;

    // What a reply that makes no sense throws on the way in: a bad length, count or text.
    private static bool IsUnreadableReply(Exception ex)
        => ex is FormatException or OverflowException or ArgumentException;

    /// <summary>
    /// V140-272: a child speaks only once it runs at low integrity, so one that couldn't get there
    /// (it ends instead), one from another build or one that never answers is refused, logged,
    /// before any file is sent to it.
    /// </summary>
    private void WaitForHello(TimeSpan deadline, ILogger log)
    {
        var late = 0;
        byte version;
        using (new Timer(_ =>
               {
                   Volatile.Write(ref late, 1);
                   TryKill(_process);
               }, null, deadline, Timeout.InfiniteTimeSpan))
        {
            try
            {
                version = DecodeHostProtocol.ReadHello(_reader);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidDataException)
            {
                var reason = Volatile.Read(ref late) == 1
                    ? Strings.Format(nameof(Strings.DecodeHostStartTimeoutFormat), deadline.TotalSeconds)
                    : DescribeStop(timedOut: false, deadline);
                log.LogError(ex, "Decode host refused: {Reason}", reason);
                throw new InvalidOperationException(reason, ex);
            }
        }

        if (version != DecodeHostProtocol.Version)
        {
            var reason = Strings.Format(nameof(Strings.DecodeHostProtocolMismatchFormat), version, DecodeHostProtocol.Version);
            log.LogError("Decode host refused: {Reason}", reason);
            throw new InvalidOperationException(reason);
        }
    }

    private string DescribeStop(bool timedOut, TimeSpan deadline)
    {
        if (timedOut)
            return Strings.Format(nameof(Strings.DecodeHostDecodeTimeoutFormat), deadline.TotalSeconds);

        try
        {
            if (_child.WaitForExit(1000))
                return Strings.Format(nameof(Strings.DecodeHostExitCodeFormat), _process.ExitCode, LastError()).TrimEnd();
        }
        catch (InvalidOperationException)
        {
        }

        return Strings.Format(nameof(Strings.DecodeHostStoppedRespondingFormat), LastError()).TrimEnd();
    }

    private void RememberError(string? line, ILogger log)
    {
        if (string.IsNullOrEmpty(line)) return;
        log.LogDebug("Decode host {Pid}: {Line}", _process.Id, line);
        lock (_lastError)
        {
            _lastError.Append(line).Append(' ');
            if (_lastError.Length > 1000)
                _lastError.Remove(0, _lastError.Length - 1000);
        }
    }

    private string LastError()
    {
        lock (_lastError)
            return _lastError.ToString().Trim();
    }

    private bool HasExited()
    {
        try
        {
            return _process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static void TryKill(Process? process)
    {
        try
        {
            if (process is { HasExited: false })
                process.Kill();
        }
        catch
        {
            // It ended on its own.
        }
    }
}
