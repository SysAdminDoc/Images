using System.Windows.Threading;
using Images.Localization;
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
}
