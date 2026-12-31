using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Images.Services;

namespace Images.Tests;

// The decode host, plugins and the script host are created inside their job object, so not even
// their first instructions run outside it.
[Collection("TimingSensitive")]
public sealed class ChildProcessJobTests
{
    private static readonly string Cmd = Path.Combine(Environment.SystemDirectory, "cmd.exe");

    [Fact]
    public void Start_ChildCannotStartAnotherProcessEvenAtOnce()
    {
        using var job = ChildProcessJob.Create(256L * 1024 * 1024);
        using var child = job.Start(CmdStart("/c", "cmd.exe /c echo inner-ran"));

        var output = child.StandardOutput.ReadToEnd();
        Assert.True(child.Process.WaitForExit(10_000));

        Assert.DoesNotContain("inner-ran", output, StringComparison.Ordinal);
        Assert.True(IsProcessInJob(child.Process));
    }

    // V140-356: every job keeps its child off the clipboard, other processes' windows, system-wide
    // settings, global atoms and other desktops; a tool that needs one lifted names it, and the child still runs.
    [Fact]
    public void Create_ClosesTheClipboardAndOtherProcessesWindowsToTheChild()
    {
        using var job = ChildProcessJob.Create(256L * 1024 * 1024);
        using var lifted = ChildProcessJob.Create(256L * 1024 * 1024, uiLimits: ChildProcessJob.AllUiLimits & ~ChildProcessJob.UiLimitHandles);
        using var child = job.Start(CmdStart("/c", "echo still-runs"));
        var output = child.StandardOutput.ReadToEnd();
        Assert.True(child.Process.WaitForExit(10_000));

        Assert.Equal(ChildProcessJob.AllUiLimits, job.UiLimits);
        Assert.Equal(0u, job.UiLimits & ~ChildProcessJob.AllUiLimits);
        Assert.NotEqual(0u, job.UiLimits & ChildProcessJob.UiLimitReadClipboard);
        Assert.Equal(ChildProcessJob.AllUiLimits & ~ChildProcessJob.UiLimitHandles, lifted.UiLimits);
        Assert.Contains("still-runs", output, StringComparison.Ordinal);
    }

    [Fact]
    public void ReadBoundedLines_DropsWhatIsPastTheCap_OnALineWithNoBreak()
    {
        var flood = new StringReader(new string('x', 10 * 1024 * 1024) + "\nlast\r\n");

        var lines = JobProcess.ReadBoundedLines(flood, JobProcess.MaxErrorLineChars).ToList();

        Assert.Equal(2, lines.Count);
        Assert.Equal(JobProcess.MaxErrorLineChars, lines[0].Length);
        Assert.Equal("last", lines[1]);
    }

    [Fact]
    public void Start_GivesTheChildItsStreamsEnvironmentAndFolder()
    {
        using var temp = TestDirectory.Create();
        var start = CmdStart("/v:on", "/c", "set /p line=& echo got !line! & echo var %IMAGES_CHILD_TEST% & cd");
        start.RedirectStandardInput = true;
        start.WorkingDirectory = temp.Path;
        start.Environment["IMAGES_CHILD_TEST"] = "value 1";

        using var job = ChildProcessJob.Create(256L * 1024 * 1024);
        using var child = job.Start(start);
        child.StandardInput.WriteLine("hello there");
        child.StandardInput.Close();
        var output = child.StandardOutput.ReadToEnd();

        Assert.True(child.Process.WaitForExit(10_000));
        Assert.Equal(0, child.Process.ExitCode);
        Assert.Contains("got hello there", output, StringComparison.Ordinal);
        Assert.Contains("var value 1", output, StringComparison.Ordinal);
        Assert.Contains(Path.GetFullPath(temp.Path).TrimEnd('\\'), output, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Start_WithoutRedirectedInput_TheChildReadsEndOfInput()
    {
        using var job = ChildProcessJob.Create(256L * 1024 * 1024);
        using var child = job.Start(CmdStart("/v:on", "/c", "set line=none& set /p line=& echo [!line!]"));

        var output = child.StandardOutput.ReadToEnd();

        Assert.True(child.Process.WaitForExit(10_000));
        // set /p leaves the variable as it was when its input ends.
        Assert.Contains("[none]", output, StringComparison.Ordinal);
        Assert.Throws<InvalidOperationException>(() => child.StandardInput);
    }

    [Fact]
    public void ClosingTheJob_EndsTheChild()
    {
        // cmd waits for a line it never gets; it can't start another program to wait with.
        var start = CmdStart("/c", "set /p line=");
        start.RedirectStandardInput = true;
        var job = ChildProcessJob.Create(256L * 1024 * 1024);
        using var child = job.Start(start);
        Assert.False(child.Process.WaitForExit(200));

        job.Dispose();

        Assert.True(child.Process.WaitForExit(10_000));
    }

    [Fact]
    public void Start_AFileThatIsNotThere_ThrowsAndLeavesNothingRunning()
    {
        using var temp = TestDirectory.Create();
        using var job = ChildProcessJob.Create(256L * 1024 * 1024);
        var start = CmdStart();
        start.FileName = Path.Combine(temp.Path, "missing.exe");

        Assert.Throws<System.ComponentModel.Win32Exception>(() => job.Start(start));
    }

    // Without .NET's lock, a program that Process.Start launches at the same moment could inherit a
    // pipe end made here, and the child's reader would wait for end-of-file until that program ends.
    [Fact]
    public void Start_TakesTheLockThatProcessStartTakes()
        => Assert.True(ChildProcessJob.SharesProcessStartLock);

    [Fact]
    public void Start_AProgramWithoutItsFullPath_IsRefused()
    {
        using var job = ChildProcessJob.Create(256L * 1024 * 1024);
        var start = CmdStart();
        start.FileName = "cmd.exe";

        Assert.Throws<ArgumentException>(() => job.Start(start));
    }

    [Theory]
    [InlineData("plain")]
    [InlineData("two words", "")]
    [InlineData("C:\\folder with space\\", "quote \" inside", "trailing\\\\")]
    [InlineData("--input", "C:\\a b\\c \"d\".png", "\\\\server\\share\\")]
    public void BuildCommandLine_ParsesBackToTheSameArguments(params string[] arguments)
    {
        var program = "C:\\Program Files\\Images\\plugin.exe";
        var line = ChildProcessJob.BuildCommandLine(program, arguments);

        Assert.Equal([program, .. arguments], ParseCommandLine(line));
    }

    private static ProcessStartInfo CmdStart(params string[] arguments)
    {
        var start = new ProcessStartInfo(Cmd)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        return start;
    }

    private static bool IsProcessInJob(Process process)
        => IsProcessInJob(process.Handle, IntPtr.Zero, out var inJob) && inJob;

    private static string[] ParseCommandLine(string line)
    {
        var argv = CommandLineToArgvW(line, out var count);
        Assert.NotEqual(IntPtr.Zero, argv);
        try
        {
            var result = new string[count];
            for (var i = 0; i < count; i++)
                result[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size))!;
            return result;
        }
        finally
        {
            LocalFree(argv);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsProcessInJob(IntPtr process, IntPtr job, [MarshalAs(UnmanagedType.Bool)] out bool result);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CommandLineToArgvW(string commandLine, out int count);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
