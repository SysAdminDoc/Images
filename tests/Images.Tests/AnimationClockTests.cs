using Images.Services;

namespace Images.Tests;

// V140-155: each frame's timer used to start after the previous frame was drawn, so drawing time
// and the timer's 15.6 ms ticks added to every frame, and 20 ms frames played near 31 ms.
public sealed class AnimationClockTests
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(15.625);
    private static readonly TimeSpan FrameDelay = TimeSpan.FromMilliseconds(20);

    [Theory]
    [InlineData(3)]   // a quick draw
    [InlineData(50)]  // a draw slower than the frame delay, so frames are skipped
    public void A100FrameLoopOf20msFrames_TakesTwoSeconds_HoweverLongEachDrawTakes(int drawMs)
    {
        var now = TimeSpan.Zero;
        var clock = new AnimationClock(() => now);
        var draw = TimeSpan.FromMilliseconds(drawMs);
        var frame = 0;
        var loops = 0;
        var wait = clock.Start(FrameDelay);
        var shown = new HashSet<int> { 0 };

        while (loops == 0 && now < TimeSpan.FromSeconds(10))
        {
            // The timer fires on the first tick at or after the wait, or once the last draw ends.
            var fireAt = TimeSpan.FromTicks((long)Math.Ceiling((double)(now + wait).Ticks / Tick.Ticks) * Tick.Ticks);
            now = fireAt > now + draw ? fireAt : now + draw;
            var step = clock.Advance(frame, 100, _ => FrameDelay, loopCount: 0, loops);
            Assert.False(step.Ended);
            (frame, loops, wait) = (step.Frame, step.CompletedLoops, step.Wait);
            shown.Add(frame);
        }

        // Frame 100 is the first frame of the second loop, due at 100 x 20 ms.
        Assert.Equal(1, loops);
        Assert.InRange(now.TotalMilliseconds, 2000, 2000 + Math.Max(drawMs, Tick.TotalMilliseconds));
        if (drawMs > FrameDelay.TotalMilliseconds)
            Assert.True(shown.Count < 100, $"{shown.Count} frames were shown; a slow draw has to skip some.");
    }

    [Fact]
    public void AFiniteLoopEndsOnItsLastFrame()
    {
        var now = TimeSpan.Zero;
        var clock = new AnimationClock(() => now);
        clock.Start(FrameDelay);

        now = TimeSpan.FromMilliseconds(500);
        var step = clock.Advance(0, 3, _ => FrameDelay, loopCount: 2, completedLoops: 0);

        Assert.True(step.Ended);
        Assert.Equal(2, step.Frame);
    }
}
