using System.Diagnostics;

namespace Images.Services;

/// <summary>
/// Keeps an animation on the file's own timeline. Each frame is due when the delays before it
/// have passed since playback started, so drawing time and the timer's 15.6 ms ticks never add up
/// from frame to frame. A frame whose time has already passed is skipped, and a loop keeps the
/// length the file gives it.
/// </summary>
internal sealed class AnimationClock
{
    private static readonly Stopwatch Running = Stopwatch.StartNew();
    private static readonly TimeSpan MinimumWait = TimeSpan.FromMilliseconds(1);
    private readonly Func<TimeSpan> _now;
    private TimeSpan _frameEnds;

    public AnimationClock(Func<TimeSpan>? now = null)
    {
        _now = now ?? (() => Running.Elapsed);
    }

    public readonly record struct Step(int Frame, int CompletedLoops, bool Ended, TimeSpan Wait);

    /// <summary>Starts timing the frame on screen now. Returns how long until the next one.</summary>
    public TimeSpan Start(TimeSpan delay)
    {
        _frameEnds = _now() + delay;
        return delay;
    }

    /// <summary>
    /// The frame that should be on screen now, counted on from <paramref name="frame"/>, and how
    /// long until the one after it. <paramref name="loopCount"/> 0 loops forever.
    /// </summary>
    public Step Advance(int frame, int frameCount, Func<int, TimeSpan> delayOf, int loopCount, int completedLoops)
    {
        var now = _now();
        // Every delay is at least the timer's floor, so this ends; the cap covers a clock that jumps.
        for (var guard = 0; now >= _frameEnds && guard < 1_000_000; guard++)
        {
            var next = frame + 1;
            if (next >= frameCount)
            {
                if (loopCount > 0 && completedLoops + 1 >= loopCount)
                    return new Step(frameCount - 1, completedLoops, Ended: true, TimeSpan.Zero);
                completedLoops++;
                next = 0;
            }

            frame = next;
            _frameEnds += delayOf(frame);
        }

        var wait = _frameEnds - now;
        return new Step(frame, completedLoops, Ended: false, wait < MinimumWait ? MinimumWait : wait);
    }
}
