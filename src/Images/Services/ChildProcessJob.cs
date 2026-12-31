using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Images.Services;

/// <summary>
/// A job object for one child: a memory cap, no further processes, and gone when closed. The
/// decode host, plugin and script host processes each get one, and <see cref="Start"/> creates the
/// child inside it, so not even its first instructions run outside the job. A job given a tool's
/// <see cref="OfflineSandbox"/> also creates its child in that AppContainer, which has no network access.
/// </summary>
internal sealed class ChildProcessJob : IDisposable
{
    private const uint LimitActiveProcess = 0x00000008;
    private const uint LimitProcessMemory = 0x00000100;
    private const uint LimitDieOnUnhandledException = 0x00000400;
    private const uint LimitKillOnJobClose = 0x00002000;
    private const int ExtendedLimitInformationClass = 9;
    private const int BasicUiRestrictionsClass = 4;

    // JOBOBJECT_BASIC_UI_RESTRICTIONS (V140-356): what a child may do outside its own windows.
    internal const uint UiLimitHandles = 0x0001;
    internal const uint UiLimitReadClipboard = 0x0002;
    internal const uint UiLimitWriteClipboard = 0x0004;
    internal const uint UiLimitSystemParameters = 0x0008;
    internal const uint UiLimitGlobalAtoms = 0x0020;
    internal const uint UiLimitDesktop = 0x0040;

    /// <summary>
    /// No other process's windows or other USER handles, no clipboard, no system-wide settings, no
    /// global atoms and no switching or making desktops. Every job gets these unless its tool is
    /// known to need one.
    /// </summary>
    internal const uint AllUiLimits = UiLimitHandles | UiLimitReadClipboard | UiLimitWriteClipboard |
        UiLimitSystemParameters | UiLimitGlobalAtoms | UiLimitDesktop;

    private readonly SafeFileHandle _handle;
    private readonly OfflineSandbox? _sandbox;

    private ChildProcessJob(SafeFileHandle handle, OfflineSandbox? sandbox)
    {
        _handle = handle;
        _sandbox = sandbox;
    }

    /// <param name="memoryLimitBytes">The child's memory cap.</param>
    /// <param name="sandbox">
    /// The tool's AppContainer to start the child in: no network, and only the files whose access
    /// list lets that container in (see <see cref="OfflineSandbox.Allow"/>). Null starts it outside one.
    /// </param>
    /// <param name="uiLimits">The UI restrictions, <see cref="AllUiLimits"/> unless the tool needs one lifted.</param>
    public static ChildProcessJob Create(long memoryLimitBytes, OfflineSandbox? sandbox = null, uint uiLimits = AllUiLimits)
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

        var ui = new BasicUiRestrictions { UiRestrictionsClass = uiLimits };
        if (uiLimits != 0 && !SetInformationJobObject(handle, BasicUiRestrictionsClass, ref ui, (uint)Marshal.SizeOf<BasicUiRestrictions>()))
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error);
        }

        return new ChildProcessJob(handle, sandbox);
    }

    // Process.Start holds this lock while it has inheritable pipe ends open, so a child that it starts
    // never inherits another child's pipe and keeps it from seeing end-of-file. Taking the same lock
    // keeps Process.Start from handing out the pipe ends made here.
    private static readonly object? ProcessStartLock =
        typeof(Process).GetField("s_createProcessLock", BindingFlags.NonPublic | BindingFlags.Static)?.GetValue(null);

    private static readonly object CreateProcessLock = ProcessStartLock ?? new object();

    /// <summary>Whether starts here and Process.Start take the same lock.</summary>
    internal static bool SharesProcessStartLock => ProcessStartLock is not null;

    /// <summary>
    /// Starts <paramref name="start"/>'s program inside this job, with its standard input, output and
    /// error on pipes. .NET's <see cref="Process"/> can only add a child to a job after it is running,
    /// which leaves a moment when it could start a program outside the job. Here the child is created
    /// suspended with the job already set, gets only its own three pipe ends, and then resumes.
    /// The program needs its full path. Output and error must be redirected; input that is not
    /// redirected reads as end-of-file.
    /// </summary>
    public JobProcess Start(ProcessStartInfo start)
    {
        ArgumentNullException.ThrowIfNull(start);
        if (start.UseShellExecute)
            throw new ArgumentException("Shell execution is not supported.", nameof(start));
        if (!start.RedirectStandardOutput || !start.RedirectStandardError)
            throw new ArgumentException("Standard output and error must both be redirected.", nameof(start));
        // No search of the current folder or PATH: the program that runs is the one named.
        if (!Path.IsPathFullyQualified(start.FileName))
            throw new ArgumentException("The program must be given by its full path.", nameof(start));

        var program = start.FileName;
        var commandLine = new StringBuilder(BuildCommandLine(program, start.ArgumentList));
        if (start.ArgumentList.Count == 0 && !string.IsNullOrEmpty(start.Arguments))
            commandLine.Append(' ').Append(start.Arguments);
        var environment = Marshal.StringToHGlobalUni(EnvironmentBlock(start));
        var directory = string.IsNullOrEmpty(start.WorkingDirectory) ? null : Path.GetFullPath(start.WorkingDirectory);
        var flags = CreateSuspended | CreateUnicodeEnvironment | ExtendedStartupInfoPresent | (start.CreateNoWindow ? CreateNoWindow : 0);

        AnonymousPipeServerStream? input = null, output = null, error = null;
        Process? process = null;
        var addedRef = false;
        var attributes = IntPtr.Zero;
        var jobList = IntPtr.Zero;
        var handleList = IntPtr.Zero;
        var containerSid = IntPtr.Zero;
        var capabilities = IntPtr.Zero;
        try
        {
            _handle.DangerousAddRef(ref addedRef);
            if (_sandbox is { } sandbox)
            {
                // No capabilities: the AppContainer gets no internetClient or privateNetwork access.
                var sid = sandbox.ContainerSid;
                sandbox.AllowCurrentDesktop();
                var sidBytes = new byte[sid.BinaryLength];
                sid.GetBinaryForm(sidBytes, 0);
                containerSid = Marshal.AllocHGlobal(sidBytes.Length);
                Marshal.Copy(sidBytes, 0, containerSid, sidBytes.Length);
                capabilities = Marshal.AllocHGlobal(Marshal.SizeOf<SecurityCapabilities>());
                Marshal.StructureToPtr(new SecurityCapabilities { AppContainerSid = containerSid }, capabilities, false);
            }

            ProcessInformation info;
            lock (CreateProcessLock)
            {
                try
                {
                    input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
                    output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
                    error = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
                    IntPtr[] inherited =
                    [
                        input.ClientSafePipeHandle.DangerousGetHandle(),
                        output.ClientSafePipeHandle.DangerousGetHandle(),
                        error.ClientSafePipeHandle.DangerousGetHandle(),
                    ];

                    jobList = Marshal.AllocHGlobal(IntPtr.Size);
                    Marshal.WriteIntPtr(jobList, _handle.DangerousGetHandle());
                    handleList = Marshal.AllocHGlobal(IntPtr.Size * inherited.Length);
                    Marshal.Copy(inherited, 0, handleList, inherited.Length);
                    var entries = new List<(int, IntPtr, int)>
                    {
                        (AttributeJobList, jobList, IntPtr.Size),
                        (AttributeHandleList, handleList, IntPtr.Size * inherited.Length),
                    };
                    if (capabilities != IntPtr.Zero)
                        entries.Add((AttributeSecurityCapabilities, capabilities, Marshal.SizeOf<SecurityCapabilities>()));
                    attributes = CreateAttributeList([.. entries]);

                    var startup = new StartupInfoEx
                    {
                        StartupInfo = new StartupInfo
                        {
                            cb = Marshal.SizeOf<StartupInfoEx>(),
                            dwFlags = StartfUseStdHandles,
                            hStdInput = inherited[0],
                            hStdOutput = inherited[1],
                            hStdError = inherited[2],
                        },
                        AttributeList = attributes,
                    };
                    if (!CreateProcess(program, commandLine, IntPtr.Zero, IntPtr.Zero, true, flags, environment, directory, ref startup, out info))
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                finally
                {
                    input?.DisposeLocalCopyOfClientHandle();
                    output?.DisposeLocalCopyOfClientHandle();
                    error?.DisposeLocalCopyOfClientHandle();
                }
            }

            try
            {
                process = Process.GetProcessById(info.dwProcessId);
                // Keeps a handle, so the exit code stays readable and the id can't be reused.
                _ = process.SafeHandle;
                if (ResumeThread(info.hThread) == uint.MaxValue)
                    throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            catch
            {
                TerminateProcess(info.hProcess, 1);
                throw;
            }
            finally
            {
                CloseHandle(info.hThread);
                CloseHandle(info.hProcess);
            }

            var child = new JobProcess(process, start.RedirectStandardInput ? input : null, output!, error!, start);
            if (!start.RedirectStandardInput)
                input!.Dispose();
            return child;
        }
        catch
        {
            process?.Dispose();
            input?.Dispose();
            output?.Dispose();
            error?.Dispose();
            throw;
        }
        finally
        {
            if (attributes != IntPtr.Zero)
            {
                DeleteProcThreadAttributeList(attributes);
                Marshal.FreeHGlobal(attributes);
            }

            Marshal.FreeHGlobal(jobList);
            Marshal.FreeHGlobal(handleList);
            Marshal.FreeHGlobal(capabilities);
            Marshal.FreeHGlobal(containerSid);
            Marshal.FreeHGlobal(environment);
            if (addedRef)
                _handle.DangerousRelease();
        }
    }

    public void Dispose() => _handle.Dispose();

    /// <summary>
    /// The program in quotes, then each argument quoted so that the C runtime's parser, and
    /// CommandLineToArgvW, read it back exactly.
    /// </summary>
    internal static string BuildCommandLine(string program, IEnumerable<string> arguments)
    {
        var line = new StringBuilder().Append('"').Append(program).Append('"');
        foreach (var argument in arguments)
        {
            line.Append(' ');
            if (argument.Length > 0 && !argument.Any(c => char.IsWhiteSpace(c) || c == '"'))
            {
                line.Append(argument);
                continue;
            }

            line.Append('"');
            var backslashes = 0;
            foreach (var c in argument)
            {
                if (c == '\\')
                {
                    backslashes++;
                    continue;
                }

                // Backslashes before a quote are escaped, and so is the quote.
                line.Append('\\', c == '"' ? backslashes * 2 + 1 : backslashes).Append(c);
                backslashes = 0;
            }

            // Backslashes before the closing quote are escaped too.
            line.Append('\\', backslashes * 2).Append('"');
        }

        return line.ToString();
    }

    private static string EnvironmentBlock(ProcessStartInfo start)
    {
        var block = new StringBuilder();
        foreach (var (name, value) in start.Environment.OrderBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (value is not null)
                block.Append(name).Append('=').Append(value).Append('\0');
        }

        if (block.Length == 0)
            block.Append('\0');
        return block.Append('\0').ToString();
    }

    private static IntPtr CreateAttributeList(params (int Attribute, IntPtr Value, int Size)[] entries)
    {
        var size = IntPtr.Zero;
        InitializeProcThreadAttributeList(IntPtr.Zero, entries.Length, 0, ref size);
        var list = Marshal.AllocHGlobal(size);
        if (!InitializeProcThreadAttributeList(list, entries.Length, 0, ref size))
        {
            var error = Marshal.GetLastWin32Error();
            Marshal.FreeHGlobal(list);
            throw new Win32Exception(error);
        }

        foreach (var (attribute, value, valueSize) in entries)
        {
            if (!UpdateProcThreadAttribute(list, 0, (IntPtr)attribute, value, (IntPtr)valueSize, IntPtr.Zero, IntPtr.Zero))
            {
                var error = Marshal.GetLastWin32Error();
                DeleteProcThreadAttributeList(list);
                Marshal.FreeHGlobal(list);
                throw new Win32Exception(error);
            }
        }

        return list;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateJobObject(IntPtr jobAttributes, string? name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, ref ExtendedLimitInformation information, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetInformationJobObject(SafeFileHandle job, int informationClass, ref BasicUiRestrictions information, uint length);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryInformationJobObject(SafeFileHandle job, int informationClass, ref BasicUiRestrictions information, uint length, IntPtr returnLength);

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicUiRestrictions
    {
        public uint UiRestrictionsClass;
    }

    /// <summary>The UI restrictions Windows holds for the job, read back from it.</summary>
    internal uint UiLimits
    {
        get
        {
            var ui = new BasicUiRestrictions();
            if (!QueryInformationJobObject(_handle, BasicUiRestrictionsClass, ref ui, (uint)Marshal.SizeOf<BasicUiRestrictions>(), IntPtr.Zero))
                throw new Win32Exception(Marshal.GetLastWin32Error());
            return ui.UiRestrictionsClass;
        }
    }

    private const uint CreateSuspended = 0x00000004;
    private const uint CreateUnicodeEnvironment = 0x00000400;
    private const uint ExtendedStartupInfoPresent = 0x00080000;
    private const uint CreateNoWindow = 0x08000000;
    private const int StartfUseStdHandles = 0x00000100;
    private const int AttributeHandleList = 0x00020002;
    private const int AttributeJobList = 0x0002000D;
    private const int AttributeSecurityCapabilities = 0x00020009;

    [DllImport("kernel32.dll", EntryPoint = "CreateProcessW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateProcess(
        string applicationName,
        StringBuilder commandLine,
        IntPtr processAttributes,
        IntPtr threadAttributes,
        [MarshalAs(UnmanagedType.Bool)] bool inheritHandles,
        uint creationFlags,
        IntPtr environment,
        string? currentDirectory,
        ref StartupInfoEx startupInfo,
        out ProcessInformation processInformation);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attribute, IntPtr value, IntPtr size, IntPtr previousValue, IntPtr returnSize);

    [DllImport("kernel32.dll")]
    private static extern void DeleteProcThreadAttributeList(IntPtr list);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint ResumeThread(IntPtr thread);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TerminateProcess(IntPtr process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct StartupInfo
    {
        public int cb;
        public IntPtr lpReserved;
        public IntPtr lpDesktop;
        public IntPtr lpTitle;
        public int dwX;
        public int dwY;
        public int dwXSize;
        public int dwYSize;
        public int dwXCountChars;
        public int dwYCountChars;
        public int dwFillAttribute;
        public int dwFlags;
        public short wShowWindow;
        public short cbReserved2;
        public IntPtr lpReserved2;
        public IntPtr hStdInput;
        public IntPtr hStdOutput;
        public IntPtr hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct StartupInfoEx
    {
        public StartupInfo StartupInfo;
        public IntPtr AttributeList;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessInformation
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public int dwProcessId;
        public int dwThreadId;
    }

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
    private struct SecurityCapabilities
    {
        public IntPtr AppContainerSid;
        public IntPtr Capabilities;
        public int CapabilityCount;
        public int Reserved;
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

/// <summary>
/// A child that <see cref="ChildProcessJob.Start"/> created, with the parent's ends of its pipes.
/// </summary>
internal sealed class JobProcess : IDisposable
{
    private readonly StreamWriter? _input;
    private Task? _errorPump;

    internal JobProcess(Process process, Stream? input, Stream output, Stream error, ProcessStartInfo start)
    {
        Process = process;
        if (input is not null)
            _input = new StreamWriter(input, start.StandardInputEncoding ?? new UTF8Encoding(false)) { AutoFlush = true };
        StandardOutput = new StreamReader(output, start.StandardOutputEncoding ?? new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
        StandardError = new StreamReader(error, start.StandardErrorEncoding ?? new UTF8Encoding(false), detectEncodingFromByteOrderMarks: true);
    }

    public Process Process { get; }

    public int Id => Process.Id;

    public StreamWriter StandardInput => _input ?? throw new InvalidOperationException("Standard input was not redirected.");

    public StreamReader StandardOutput { get; }

    public StreamReader StandardError { get; }

    /// <summary>The longest standard error line kept; the rest of a longer line is read and dropped.</summary>
    public const int MaxErrorLineChars = 4096;

    /// <summary>Reads standard error a line at a time on its own thread until the child closes it.</summary>
    public void PumpErrorLines(Action<string> line)
    {
        _errorPump = Task.Factory.StartNew(() =>
        {
            try
            {
                foreach (var next in ReadBoundedLines(StandardError, MaxErrorLineChars))
                    line(next);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                // The child or this object is gone.
            }
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    /// <summary>
    /// Lines of at most <paramref name="maxChars"/>. A child that writes megabytes with no line break
    /// would otherwise grow one string until its time limit; here the extra is read and dropped.
    /// </summary>
    internal static IEnumerable<string> ReadBoundedLines(TextReader reader, int maxChars)
    {
        var buffer = new char[4096];
        var line = new StringBuilder();
        var dropping = false;
        int read;
        while ((read = reader.Read(buffer, 0, buffer.Length)) > 0)
        {
            for (var i = 0; i < read; i++)
            {
                var character = buffer[i];
                if (character == '\n')
                {
                    if (!dropping)
                    {
                        if (line.Length > 0 && line[^1] == '\r')
                            line.Length--;
                        yield return line.ToString();
                    }

                    line.Clear();
                    dropping = false;
                }
                else if (!dropping)
                {
                    line.Append(character);
                    if (line.Length >= maxChars)
                    {
                        yield return line.ToString();
                        line.Clear();
                        dropping = true;
                    }
                }
            }
        }

        if (!dropping && line.Length > 0)
            yield return line.ToString();
    }

    /// <summary>Waits for the child to end and then, in the time left, for its last error lines.</summary>
    public bool WaitForExit(int milliseconds)
    {
        var clock = Stopwatch.StartNew();
        if (!Process.WaitForExit(milliseconds))
            return false;
        _errorPump?.Wait(Math.Max(0, milliseconds - (int)clock.ElapsedMilliseconds));
        return true;
    }

    public void Dispose()
    {
        try
        {
            _input?.Dispose();
        }
        catch (IOException)
        {
            // The child closed its end first.
        }

        StandardOutput.Dispose();
        StandardError.Dispose();
        Process.Dispose();
    }
}
