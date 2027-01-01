using System.Diagnostics;
using System.IO;
using System.Text;
using Images.Localization;

namespace Images.Services;

internal enum BoundedProcessStatus
{
    Completed,
    TimedOut,
    OutputLimitExceeded,
    StartFailed,
}

internal sealed record BoundedProcessResult(
    BoundedProcessStatus Status,
    int? ExitCode,
    string StandardOutput,
    string StandardError)
{
    public bool TimedOut => Status == BoundedProcessStatus.TimedOut;
    public bool OutputLimitExceeded => Status == BoundedProcessStatus.OutputLimitExceeded;
}

/// <summary>
/// Runs a redirected child process while retaining no more than the configured bytes from
/// either output stream. Both streams continue draining concurrently until the child exits;
/// reaching a limit terminates the complete child process tree.
/// </summary>
internal static class BoundedProcessRunner
{
    public const int VersionProbeOutputLimitBytes = 256 * 1024;
    public const int OperationOutputLimitBytes = 4 * 1024 * 1024;

    private static readonly TimeSpan TerminationDrainTimeout = TimeSpan.FromSeconds(5);

    /// <param name="started">
    /// Called with the child as soon as it has started, before its output is read and before the
    /// time limit runs. If it throws, the child is ended and the exception is passed on.
    /// </param>
    /// <param name="job">
    /// When given, the child is created inside this job (<see cref="ChildProcessJob.Start"/>), so it
    /// is under the job's limits from its first instruction.
    /// </param>
    public static BoundedProcessResult Run(
        ProcessStartInfo startInfo,
        int timeoutMilliseconds,
        int standardOutputLimitBytes,
        int standardErrorLimitBytes,
        Action<Process>? started = null,
        ChildProcessJob? job = null)
        => RunAsync(
                startInfo,
                timeoutMilliseconds,
                standardOutputLimitBytes,
                standardErrorLimitBytes,
                started,
                job)
            .GetAwaiter()
            .GetResult();

    private static async Task<BoundedProcessResult> RunAsync(
        ProcessStartInfo startInfo,
        int timeoutMilliseconds,
        int standardOutputLimitBytes,
        int standardErrorLimitBytes,
        Action<Process>? started,
        ChildProcessJob? job)
    {
        ArgumentNullException.ThrowIfNull(startInfo);
        ArgumentOutOfRangeException.ThrowIfLessThan(standardOutputLimitBytes, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(standardErrorLimitBytes, 1);
        if (timeoutMilliseconds < Timeout.Infinite)
            throw new ArgumentOutOfRangeException(nameof(timeoutMilliseconds));
        if (!startInfo.RedirectStandardOutput || !startInfo.RedirectStandardError)
            throw new ArgumentException(Strings.ChildProcessRedirectRequired, nameof(startInfo));
        if (startInfo.UseShellExecute)
            throw new ArgumentException(Strings.ChildProcessNoShell, nameof(startInfo));

        using var child = job?.Start(startInfo);
        using var ownProcess = child is null ? new Process { StartInfo = startInfo } : null;
        if (ownProcess is not null && !ownProcess.Start())
            return new BoundedProcessResult(BoundedProcessStatus.StartFailed, null, "", "");

        var process = child?.Process ?? ownProcess!;
        var standardOutput = child?.StandardOutput ?? process.StandardOutput;
        var standardError = child?.StandardError ?? process.StandardError;

        if (started is not null)
        {
            try
            {
                started(process);
            }
            catch
            {
                TryKillProcessTree(process);
                throw;
            }
        }

        var limitReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stdoutTask = DrainAsync(
            standardOutput.BaseStream,
            standardOutput.CurrentEncoding,
            standardOutputLimitBytes,
            limitReached);
        var stderrTask = DrainAsync(
            standardError.BaseStream,
            standardError.CurrentEncoding,
            standardErrorLimitBytes,
            limitReached);
        var exitTask = process.WaitForExitAsync();
        var timeoutTask = timeoutMilliseconds == Timeout.Infinite
            ? Task.Delay(Timeout.InfiniteTimeSpan)
            : Task.Delay(timeoutMilliseconds);

        var first = await Task.WhenAny(exitTask, timeoutTask, limitReached.Task).ConfigureAwait(false);
        var status = first == limitReached.Task
            ? BoundedProcessStatus.OutputLimitExceeded
            : first == timeoutTask
                ? BoundedProcessStatus.TimedOut
                : BoundedProcessStatus.Completed;

        if (status != BoundedProcessStatus.Completed)
            TryKillProcessTree(process);

        await WaitForTerminationAndDrainAsync(exitTask, stdoutTask, stderrTask).ConfigureAwait(false);

        var stdout = GetCompletedDrain(stdoutTask);
        var stderr = GetCompletedDrain(stderrTask);
        if (stdout.LimitExceeded || stderr.LimitExceeded)
            status = BoundedProcessStatus.OutputLimitExceeded;

        int? exitCode = null;
        try
        {
            if (process.HasExited)
                exitCode = process.ExitCode;
        }
        catch (InvalidOperationException)
        {
        }

        return new BoundedProcessResult(status, exitCode, stdout.Text, stderr.Text);
    }

    private static async Task<DrainResult> DrainAsync(
        Stream stream,
        Encoding encoding,
        int limitBytes,
        TaskCompletionSource limitReached)
    {
        using var retained = new MemoryStream(capacity: Math.Min(limitBytes, 64 * 1024));
        var buffer = new byte[16 * 1024];
        var exceeded = false;

        while (true)
        {
            var read = await stream.ReadAsync(buffer).ConfigureAwait(false);
            if (read == 0)
                break;

            var remaining = limitBytes - checked((int)retained.Length);
            if (remaining > 0)
                retained.Write(buffer, 0, Math.Min(remaining, read));

            if (retained.Length >= limitBytes)
            {
                exceeded = true;
                limitReached.TrySetResult();
            }
        }

        return new DrainResult(encoding.GetString(retained.GetBuffer(), 0, checked((int)retained.Length)), exceeded);
    }

    private static async Task WaitForTerminationAndDrainAsync(
        Task exitTask,
        Task<DrainResult> stdoutTask,
        Task<DrainResult> stderrTask)
    {
        try
        {
            var all = Task.WhenAll(exitTask, stdoutTask, stderrTask);
            await Task.WhenAny(all, Task.Delay(TerminationDrainTimeout)).ConfigureAwait(false);
        }
        catch
        {
            // The caller receives whatever bounded output completed before termination.
        }
    }

    private static DrainResult GetCompletedDrain(Task<DrainResult> task)
    {
        try
        {
            return task.IsCompletedSuccessfully ? task.Result : new DrainResult("", false);
        }
        catch
        {
            return new DrainResult("", false);
        }
    }

    private static void TryKillProcessTree(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch
        {
        }
    }

    private sealed record DrainResult(string Text, bool LimitExceeded);
}
