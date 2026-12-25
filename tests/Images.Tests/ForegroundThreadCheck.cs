using Microsoft.Diagnostics.Runtime;

[assembly: AssemblyFixture(typeof(Images.Tests.ForegroundThreadCheck))]

namespace Images.Tests;

/// <summary>
/// V140-93: a foreground thread still alive when the tests end keeps the test process from exiting,
/// and xUnit then forces it out with exit code 1 even though every test passed. This runs once after
/// the whole assembly and fails, with each leftover thread's stack, so the run says which test left
/// it instead of a bare non-zero exit.
/// </summary>
public sealed class ForegroundThreadCheck : IDisposable
{
    private static readonly TimeSpan SettleTime = TimeSpan.FromSeconds(5);

    public void Dispose()
    {
        // A window thread that is shutting its dispatcher down gets a moment to finish.
        var deadline = DateTime.UtcNow + SettleTime;
        var leftovers = FindForegroundThreads();
        while (leftovers.Count > 0 && DateTime.UtcNow < deadline)
        {
            Thread.Sleep(250);
            leftovers = FindForegroundThreads();
        }

        if (leftovers.Count > 0)
        {
            throw new InvalidOperationException(
                $"{leftovers.Count} foreground thread(s) were still running after the last test, which keeps the test process from exiting. " +
                "Make them background threads or end them in the test that starts them:" + Environment.NewLine + Environment.NewLine +
                string.Join(Environment.NewLine + Environment.NewLine, leftovers));
        }
    }

    /// <summary>Live managed threads that would hold the process open, each with its top frames.</summary>
    internal static IReadOnlyList<string> FindForegroundThreads()
    {
        using var target = DataTarget.CreateSnapshotAndAttach(Environment.ProcessId);
        // The runtime this process runs on ships its own DAC; without the path ClrMD asks the symbol
        // server for one, which fails offline.
        var dac = System.IO.Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), "mscordaccore.dll");
        using var runtime = target.ClrVersions[0].CreateRuntime(dac);
        var current = Environment.CurrentManagedThreadId;
        var found = new List<string>();
        foreach (var thread in runtime.Threads)
        {
            if (!thread.IsAlive || thread.IsFinalizer || thread.IsGc)
                continue;
            if ((thread.State & (ClrThreadState.TS_Background | ClrThreadState.TS_Unstarted | ClrThreadState.TS_Dead)) != 0)
                continue;
            if (thread.ManagedThreadId == current)
                continue;

            var stack = thread.EnumerateStackTrace().ToList();
            // The runner's own threads (its entry point waiting for the run, its message bus) end with it.
            var entry = stack.LastOrDefault(frame => frame.Method?.Type?.Name is { } type && !type.StartsWith("System.", StringComparison.Ordinal))
                ?.Method?.Type?.Name;
            if (entry is not null && entry.StartsWith("Xunit.", StringComparison.Ordinal))
                continue;

            var frames = stack
                .Select(frame => frame.Method?.Signature ?? frame.FrameName ?? frame.Kind.ToString())
                .Take(30);
            found.Add($"Managed thread {thread.ManagedThreadId} (OS thread {thread.OSThreadId}):" + Environment.NewLine +
                "    " + string.Join(Environment.NewLine + "    ", frames));
        }

        return found;
    }
}

public sealed class ForegroundThreadCheckTests
{
    [Fact]
    public void AForegroundThreadStillRunning_IsListedWithItsStack_AndGoneOnceItEnds()
    {
        using var release = new ManualResetEventSlim();
        var thread = new Thread(() => release.Wait()) { IsBackground = false, Name = "left running" };
        thread.Start();
        try
        {
            var found = ForegroundThreadCheck.FindForegroundThreads();
            Assert.Contains(found, entry => entry.Contains($"Managed thread {thread.ManagedThreadId} ", StringComparison.Ordinal)
                && entry.Contains(nameof(AForegroundThreadStillRunning_IsListedWithItsStack_AndGoneOnceItEnds), StringComparison.Ordinal));
        }
        finally
        {
            release.Set();
            Assert.True(thread.Join(TimeSpan.FromSeconds(10)));
        }

        Assert.DoesNotContain(ForegroundThreadCheck.FindForegroundThreads(),
            entry => entry.Contains($"Managed thread {thread.ManagedThreadId} ", StringComparison.Ordinal));
    }
}
