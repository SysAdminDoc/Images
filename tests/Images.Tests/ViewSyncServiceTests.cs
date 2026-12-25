using System.Collections.Concurrent;
using System.Diagnostics;
using Images.Services;

namespace Images.Tests;

public sealed class ViewSyncServiceTests
{
    [Fact]
    public async Task TwoWindowsShareViewsAndTurningOffInOneStopsTheOther()
    {
        var prefix = $"Images.ViewSyncTest.{Guid.NewGuid():N}.";
        var received = new BlockingCollection<(SyncedView View, long At)>();
        var turnedOff = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var left = ViewSyncService.Start(_ => { }, () => { }, prefix, "left");
        using var right = ViewSyncService.Start(view => received.Add((view, Stopwatch.GetTimestamp())), turnedOff.SetResult, prefix, "right");

        left.Publish(new SyncedView(2, 0.1, -0.2));
        Assert.True(received.TryTake(out var first, TimeSpan.FromSeconds(5)), "The first view never arrived.");
        Assert.Equal(new SyncedView(2, 0.1, -0.2), first.View);

        // Once connected, a change has to reach the other window well inside a frame or two. The
        // fastest of five sends is measured: a delay in the sync path slows every one of them,
        // while the capped test runner's scheduling only stalls some.
        var latency = TimeSpan.MaxValue;
        for (var i = 1; i <= 5; i++)
        {
            var view = new SyncedView(4.5, -0.3, 0.05 * i);
            var sentAt = Stopwatch.GetTimestamp();
            left.Publish(view);
            Assert.True(received.TryTake(out var next, TimeSpan.FromSeconds(5)), "A later view never arrived.");
            Assert.Equal(view, next.View);
            var took = Stopwatch.GetElapsedTime(sentAt, next.At);
            if (took < latency)
                latency = took;
        }
        TestContext.Current.SendDiagnosticMessage($"View sync latency: {latency.TotalMilliseconds:0.0} ms");
        Assert.True(latency < TimeSpan.FromMilliseconds(50), $"Took {latency.TotalMilliseconds:0.0} ms.");

        await left.TurnOffAsync();
        await turnedOff.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Theory]
    [InlineData("v 2 0.1 -0.2", true)]
    [InlineData("v NaN 0 0", false)]
    [InlineData("v 0 0 0", false)]
    [InlineData("v 500 0 0", false)]
    [InlineData("v 2 0.1", false)]
    [InlineData("open C:\\x.jpg", false)]
    public void OnlyWellFormedViewsAreAccepted(string line, bool accepted)
    {
        Assert.Equal(accepted, ViewSyncService.TryParse(line, out var view));
        if (accepted)
            Assert.Equal(line, ViewSyncService.Format(view));
    }
}
