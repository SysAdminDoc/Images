using System.Diagnostics;
using Images.Services;

namespace Images.Tests;

public sealed class SingleInstanceServiceTests
{
    private static string UniquePipe() => $"Images.Tests.{Guid.NewGuid():N}";

    [Fact]
    public async Task HandOff_GivesThePathToTheOpenWindowAndReturnsQuickly()
    {
        var pipe = UniquePipe();
        var received = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = SingleInstanceService.Listen(path =>
        {
            received.TrySetResult(path);
            return Task.FromResult(true);
        }, pipe);
        Assert.NotNull(listener);

        // A second listener on the same name means another window already answers.
        Assert.Null(SingleInstanceService.Listen(_ => Task.FromResult(true), pipe));

        var path = @"C:\Pictures\Ünïcode photo.jpg";
        var clock = Stopwatch.StartNew();
        var handedOff = await Task.Run(() => SingleInstanceService.TryHandOff(path, pipeName: pipe));
        clock.Stop();

        Assert.True(handedOff);
        Assert.Equal(path, await received.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(clock.ElapsedMilliseconds < 300, $"Hand-off took {clock.ElapsedMilliseconds} ms.");
    }

    [Fact]
    public async Task HandOff_IsAnsweredBeforeASlowOpen_SoTheLaunchNeverStartsASecondWindow()
    {
        var pipe = UniquePipe();
        var opened = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = SingleInstanceService.Listen(
            _ => Task.FromResult(true),
            pipe,
            open: async path =>
            {
                // A large RAW decoding on the window's thread.
                await Task.Delay(TimeSpan.FromSeconds(2));
                opened.TrySetResult(path);
            });

        var handedOff = await Task.Run(() => SingleInstanceService.TryHandOff(@"C:\Pictures\big.cr3", pipeName: pipe));

        Assert.True(handedOff);
        Assert.False(opened.Task.IsCompleted);
        Assert.Equal(@"C:\Pictures\big.cr3", await opened.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task HandOff_StartsNormallyWhenNoWindowAnswersOrTheWindowHangs()
    {
        var clock = Stopwatch.StartNew();
        Assert.False(SingleInstanceService.TryHandOff(@"C:\a.jpg", pipeName: UniquePipe()));
        Assert.True(clock.ElapsedMilliseconds < 300, $"Missing pipe took {clock.ElapsedMilliseconds} ms.");

        var pipe = UniquePipe();
        var never = new TaskCompletionSource<bool>();
        using var hung = SingleInstanceService.Listen(_ => never.Task, pipe);
        clock.Restart();
        var handedOff = await Task.Run(() => SingleInstanceService.TryHandOff(@"C:\a.jpg", TimeSpan.FromMilliseconds(250), pipe));
        clock.Stop();

        Assert.False(handedOff);
        Assert.True(clock.ElapsedMilliseconds < 1000, $"Hung window took {clock.ElapsedMilliseconds} ms.");
    }
}
