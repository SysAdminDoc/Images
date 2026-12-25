using System.Windows.Threading;
using Images.Localization;
using Images.Services;
using Images.ViewModels;

namespace Images.Tests;

// V110-09: the slideshow's stepping moved out of MainViewModel into SlideshowController, which
// makes it testable without a folder of pictures.
[Collection("WpfSmoke")]
public sealed class SlideshowControllerTests
{
    [Fact]
    public void Ticks_StepInOrder_StartOverWhenLooping_WaitOutABusyViewer_AndStopOnTheLastPictureWhenNot()
        => WindowThread.Run(async () =>
        {
            var current = 0;
            var busy = false;
            var flushed = 0;
            var steps = new List<(SlideshowStep Step, int Index)>();
            var toasts = new List<string>();
            using var slideshow = new SlideshowController(
                Dispatcher.CurrentDispatcher,
                () => false,
                () => busy,
                () => flushed++,
                () => (3, current),
                (step, index) =>
                {
                    steps.Add((step, index));
                    current = index;
                    return Task.FromResult(true);
                },
                toasts.Add);

            // Ticks are driven by hand; the timer's own interval never comes due during the test.
            slideshow.IntervalSeconds = 60;
            slideshow.Start();
            Assert.True(slideshow.IsActive);
            Assert.Equal(string.Format(Strings.Slideshow_Playing, 60), slideshow.StatusText);

            await slideshow.TickAsync();
            await slideshow.TickAsync();
            await slideshow.TickAsync();
            Assert.Equal(new[] { (SlideshowStep.Next, 1), (SlideshowStep.Next, 2), (SlideshowStep.First, 0) }, steps);
            Assert.Equal(3, flushed);
            Assert.True(slideshow.IsTimerRunning);

            busy = true;
            await slideshow.TickAsync();
            Assert.Equal(3, steps.Count);
            Assert.True(slideshow.IsTimerRunning);
            busy = false;

            slideshow.Loop = false;
            current = 2;
            await slideshow.TickAsync();
            Assert.False(slideshow.IsActive);
            Assert.Equal(3, steps.Count);
            Assert.Equal(Strings.MainToastSlideshowStopped, toasts[^1]);
            Assert.Equal("", slideshow.StatusText);
        });

    // V140-152: Windows is told the display is in use while a slideshow plays, and told it isn't
    // the moment the slideshow pauses, stops or its window goes away mid-show.
    [Fact]
    public void Display_IsHeldAwakeWhilePlaying_AndReleasedOnPause_Stop_AndClose()
        => WindowThread.Run(() =>
        {
            const uint Hold = DisplayAwake.Continuous | DisplayAwake.DisplayRequired;
            const uint Release = DisplayAwake.Continuous;
            var power = new List<uint>();
            var slideshow = new SlideshowController(
                Dispatcher.CurrentDispatcher,
                () => false,
                () => false,
                () => { },
                () => (3, 0),
                (_, _) => Task.FromResult(true),
                _ => { },
                new DisplayAwake(flags =>
                {
                    power.Add(flags);
                    return 0;
                }));
            slideshow.IntervalSeconds = 60;

            slideshow.Start();
            Assert.Equal(new[] { Hold }, power);

            slideshow.PauseResume();
            slideshow.PauseResume();
            Assert.Equal(new[] { Hold, Release, Hold }, power);

            slideshow.Stop(showToast: false);
            slideshow.Stop(showToast: false);
            Assert.Equal(new[] { Hold, Release, Hold, Release }, power);

            // The window closes in the middle of a show.
            slideshow.Start();
            slideshow.Dispose();
            slideshow.Dispose();
            Assert.Equal(new[] { Hold, Release, Hold, Release, Hold, Release }, power);
            return Task.CompletedTask;
        });
}
