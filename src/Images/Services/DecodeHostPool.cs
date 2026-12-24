using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Win32.SafeHandles;

namespace Images.Services;

/// <summary>A decode that failed in the child, or a child that crashed, ran out of memory or time.</summary>
public sealed class DecodeHostException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Decodes pictures in Images.DecodeHost.exe instead of in the viewer. Each child runs in its own job
/// object, which caps its memory, stops it from starting programs and ends it when the viewer
/// closes; it lowers itself to low integrity before reading anything. A decode that takes longer
/// than the deadline is stopped by ending the child. A child serves request after request and is
/// replaced after a crash, a kill or a while without work.
/// </summary>
public sealed class DecodeHostPool : IDisposable
{
    public const string HostFileName = "Images.DecodeHost.exe";
    public const long DefaultMemoryLimitBytes = 3L * 1024 * 1024 * 1024;
    public const int MaxEdge = 8192;
    public static readonly TimeSpan DefaultDeadline = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan IdleLifetime = TimeSpan.FromSeconds(30);

    private static readonly Lazy<DecodeHostPool?> DefaultPool = new(CreateDefault);
    private static int _workDirectorySwept;

    private readonly string _hostPath;
    private readonly long _memoryLimitBytes;
    private readonly TimeSpan _deadline;
    private readonly SemaphoreSlim _slots;
    private readonly object _sync = new();
    private readonly List<DecodeHostProcess> _idle = [];
    private readonly Timer _trimTimer;
    private readonly ILogger _log = Log.For<DecodeHostPool>();
    private bool _disposed;

    public DecodeHostPool(string hostPath, int maxHosts = 2, TimeSpan? deadline = null, long memoryLimitBytes = DefaultMemoryLimitBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(hostPath);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxHosts, 1);
        _hostPath = Path.GetFullPath(hostPath);
        _memoryLimitBytes = memoryLimitBytes;
        _deadline = deadline ?? DefaultDeadline;
        _slots = new SemaphoreSlim(maxHosts, maxHosts);
        _trimTimer = new Timer(_ => TrimIdle());
    }

    /// <summary>The pool for the decode host beside Images.exe, or null when it isn't there (a plain build).</summary>
    public static DecodeHostPool? Default => DefaultPool.Value;

    /// <summary>Raised with the child's process id once a request is on its way. For tests.</summary>
    internal event Action<int>? RequestSent;

    /// <summary>
    /// Decodes <paramref name="frame"/> of <paramref name="path"/>, shrunk so neither edge passes
    /// <paramref name="maxEdge"/>. A file the child can't open throws <see cref="IOException"/>
    /// or <see cref="UnauthorizedAccessException"/>, a picture it can't decode, or a child that
    /// stops, throws <see cref="DecodeHostException"/>.
    /// </summary>
    public DecodedPixels Decode(string path, int maxEdge, int frame = 0, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxEdge, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxEdge, MaxEdge);
        ArgumentOutOfRangeException.ThrowIfNegative(frame);
        ObjectDisposedException.ThrowIf(_disposed, this);

        _slots.Wait(cancellationToken);
        DecodeHostProcess? host = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            host = TakeIdle() ?? DecodeHostProcess.Start(_hostPath, _memoryLimitBytes, WorkDirectory(), _log);
            return host.Decode(new DecodeHostRequest(Path.GetFullPath(path), maxEdge, frame), _deadline, RequestSent);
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

    private static DecodeHostPool? CreateDefault()
        => FindHost(AppContext.BaseDirectory) is { } path ? new DecodeHostPool(path) : null;

    // The app host starts nothing without its assembly and runtimeconfig. A copy without them failed
    // every thumbnail, so it counts as missing and thumbnails decode inside the viewer.
    internal static string? FindHost(string directory)
    {
        var path = Path.Combine(directory, HostFileName);
        var stem = Path.GetFileNameWithoutExtension(HostFileName);
        var missing = new[] { HostFileName, stem + ".dll", stem + ".runtimeconfig.json" }
            .FirstOrDefault(file => !File.Exists(Path.Combine(directory, file)));
        if (missing is null)
            return path;

        Log.For<DecodeHostPool>().LogWarning("{File} is missing, so thumbnails decode inside the viewer.", missing);
        return null;
    }

    private DecodeHostProcess? TakeIdle()
    {
        lock (_sync)
        {
            while (_idle.Count > 0)
            {
                var host = _idle[^1];
                _idle.RemoveAt(_idle.Count - 1);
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
                _trimTimer.Change(IdleLifetime, Timeout.InfiniteTimeSpan);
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
            var cutoff = DateTime.UtcNow - IdleLifetime;
            expired.AddRange(_idle.Where(host => host.LastUsedUtc <= cutoff || !host.IsUsable));
            _idle.RemoveAll(expired.Contains);
            if (!_disposed && _idle.Count > 0)
                _trimTimer.Change(IdleLifetime, Timeout.InfiniteTimeSpan);
        }

        foreach (var host in expired)
            host.Dispose();
    }

    /// <summary>
    /// A folder a low-integrity child can write to, for ImageMagick's temporary files. Under
    /// %LOCALAPPDATA%Low, which Windows labels low integrity for exactly this.
    /// </summary>
    private static string WorkDirectory()
    {
        var localLow = TryGetLocalAppDataLow() ?? Path.GetTempPath();
        var path = Path.Combine(localLow, "Images", "DecodeHost");
        Directory.CreateDirectory(path);
        if (Interlocked.Exchange(ref _workDirectorySwept, 1) == 0)
            DeleteLeftovers(path);
        return path;
    }

    // A child that was ended can't delete its ImageMagick configuration and temporary files.
    private static void DeleteLeftovers(string path)
    {
        var cutoff = DateTime.UtcNow - TimeSpan.FromDays(1);
        try
        {
            foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos())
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
    private readonly Process _process;
    private readonly DecodeHostJob _job;
    private readonly BinaryWriter _writer;
    private readonly BinaryReader _reader;
    private readonly StringBuilder _lastError = new();
    private bool _broken;

    private DecodeHostProcess(Process process, DecodeHostJob job)
    {
        _process = process;
        _job = job;
        _writer = new BinaryWriter(process.StandardInput.BaseStream, Encoding.UTF8, leaveOpen: true);
        _reader = new BinaryReader(process.StandardOutput.BaseStream, Encoding.UTF8, leaveOpen: true);
        LastUsedUtc = DateTime.UtcNow;
    }

    public int ProcessId => _process.Id;

    public DateTime LastUsedUtc { get; private set; }

    public bool IsUsable => !_broken && !HasExited();

    public static DecodeHostProcess Start(string hostPath, long memoryLimitBytes, string workDirectory, ILogger log)
    {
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

        DecodeHostJob? job = null;
        Process? process = null;
        try
        {
            job = DecodeHostJob.Create(memoryLimitBytes);
            process = Process.Start(start) ?? throw new IOException("The decoder did not start.");
            // Until this returns the child only runs the runtime's startup: it reads no request before it.
            job.Assign(process);
            var host = new DecodeHostProcess(process, job);
            process.ErrorDataReceived += (_, e) => host.RememberError(e.Data, log);
            process.BeginErrorReadLine();
            return host;
        }
        catch (Exception ex)
        {
            TryKill(process);
            process?.Dispose();
            job?.Dispose();
            // Something about this PC, not the file, so the file isn't marked as undecodable.
            if (ex is IOException)
                throw;
            throw new IOException($"The decoder could not start: {ex.Message}", ex);
        }
    }

    public DecodedPixels Decode(DecodeHostRequest request, TimeSpan deadline, Action<int>? requestSent)
    {
        const int running = 0, answered = 1, late = 2;
        var state = running;
        DecodeHostReply reply;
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
                DecodeHostProtocol.WriteRequest(_writer, request);
                requestSent?.Invoke(ProcessId);
                reply = DecodeHostProtocol.ReadReply(_reader, request.MaxSize);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidDataException)
            {
                // EndOfStreamException is an IOException: the child closed its end, most likely by dying.
                _broken = true;
                var timedOut = Interlocked.Exchange(ref state, answered) == late;
                TryKill(_process);
                throw new DecodeHostException(DescribeStop(timedOut, deadline), ex);
            }
        }

        LastUsedUtc = DateTime.UtcNow;
        if (Interlocked.CompareExchange(ref state, answered, running) == late)
            _broken = true;
        if (reply.Pixels is { } pixels)
            return pixels;

        // A file that can't be opened right now may open later, so it isn't a decode failure.
        throw reply.ErrorKind switch
        {
            nameof(UnauthorizedAccessException) => new UnauthorizedAccessException(reply.ErrorMessage),
            nameof(IOException) or nameof(FileNotFoundException) or nameof(DirectoryNotFoundException) or
                nameof(PathTooLongException) => new IOException(reply.ErrorMessage),
            _ => new DecodeHostException($"{reply.ErrorKind}: {reply.ErrorMessage}"),
        };
    }

    public void Dispose()
    {
        _broken = true;
        try
        {
            // Closing its input ends the child's loop; the job ends it if it doesn't stop.
            _process.StandardInput.Close();
            _process.WaitForExit(500);
        }
        catch
        {
            // It may already be gone.
        }

        _job.Dispose();
        _process.Dispose();
    }

    private string DescribeStop(bool timedOut, TimeSpan deadline)
    {
        if (timedOut)
            return $"The decoder took longer than {deadline.TotalSeconds:0.#} s and was stopped.";

        try
        {
            if (_process.WaitForExit(1000))
                return $"The decoder stopped (exit code 0x{_process.ExitCode:X8}). {LastError()}".TrimEnd();
        }
        catch (InvalidOperationException)
        {
        }

        return $"The decoder stopped responding. {LastError()}".TrimEnd();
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

/// <summary>A job object for one child: a memory cap, no further processes, and gone when closed.</summary>
internal sealed class DecodeHostJob : IDisposable
{
    private const uint LimitActiveProcess = 0x00000008;
    private const uint LimitProcessMemory = 0x00000100;
    private const uint LimitDieOnUnhandledException = 0x00000400;
    private const uint LimitKillOnJobClose = 0x00002000;
    private const int ExtendedLimitInformationClass = 9;

    private readonly SafeFileHandle _handle;

    private DecodeHostJob(SafeFileHandle handle) => _handle = handle;

    public static DecodeHostJob Create(long memoryLimitBytes)
    {
        var handle = CreateJobObject(IntPtr.Zero, null);
        if (handle.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error());

        var limits = new ExtendedLimitInformation
        {
            BasicLimitInformation = new BasicLimitInformation
            {
                LimitFlags = LimitActiveProcess | LimitProcessMemory | LimitDieOnUnhandledException | LimitKillOnJobClose,
                ActiveProcessLimit = 1,
            },
            ProcessMemoryLimit = (nuint)memoryLimitBytes,
        };

        if (!SetInformationJobObject(handle, ExtendedLimitInformationClass, ref limits, (uint)Marshal.SizeOf<ExtendedLimitInformation>()))
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error);
        }

        return new DecodeHostJob(handle);
    }

    public void Assign(Process process)
    {
        if (!AssignProcessToJobObject(_handle, process.Handle))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    public void Dispose() => _handle.Dispose();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr jobAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, ref ExtendedLimitInformation information, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle job, IntPtr process);

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicLimitInformation
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public nuint MinimumWorkingSetSize;
        public nuint MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public nuint Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoCounters
    {
        public ulong ReadOperationCount;
        public ulong WriteOperationCount;
        public ulong OtherOperationCount;
        public ulong ReadTransferCount;
        public ulong WriteTransferCount;
        public ulong OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtendedLimitInformation
    {
        public BasicLimitInformation BasicLimitInformation;
        public IoCounters IoInfo;
        public nuint ProcessMemoryLimit;
        public nuint JobMemoryLimit;
        public nuint PeakProcessMemoryUsed;
        public nuint PeakJobMemoryUsed;
    }
}
