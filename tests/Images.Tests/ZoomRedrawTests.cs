using Images.Services;

namespace Images.Tests;

public sealed class ZoomRedrawTests
{
    [Theory]
    [InlineData(48, 24, 48)]
    [InlineData(48, 24, 30)]
    [InlineData(48, 24, 48.4)]
    [InlineData(48, 24, 0)]
    [InlineData(48, 24, double.NaN)]
    [InlineData(0, 24, 480)]
    [InlineData(8192, 100, 20000)]
    [InlineData(12000, 9000, 20000)]
    public void GetSize_KeepsThePictureWhenItsPixelsAreEnough(int width, int height, double shownWidth)
        => Assert.Null(ZoomRedraw.GetSize(width, height, shownWidth));

    [Theory]
    [InlineData(48, 24, 480, 480, 240)]
    [InlineData(24, 48, 240, 240, 480)]
    [InlineData(48, 24, 481.3, 481, 241)]
    [InlineData(1000, 1, 2000, 2000, 2)]
    public void GetSize_FollowsTheSizeOnScreen(int width, int height, double shownWidth, int expectedWidth, int expectedHeight)
        => Assert.Equal(new RedrawSize(expectedWidth, expectedHeight), ZoomRedraw.GetSize(width, height, shownWidth));

    [Theory]
    [InlineData(48, 24, 100_000, 8192, 4096)]
    [InlineData(24, 48, 100_000, 4096, 8192)]
    [InlineData(300, 300, 8193, 8192, 8192)]
    public void GetSize_StopsAtTheLongestSide(int width, int height, double shownWidth, int expectedWidth, int expectedHeight)
        => Assert.Equal(new RedrawSize(expectedWidth, expectedHeight), ZoomRedraw.GetSize(width, height, shownWidth));

    [Fact]
    public void Request_DrawsOnceTheZoomHasSettled()
    {
        var run = new Run();

        run.Redraw.Request(new RedrawSize(200, 100));
        Assert.Equal([TimeSpan.FromMilliseconds(300)], run.Waits);
        Assert.Empty(run.Drawn);

        run.FinishWait(0);
        Assert.Equal([new RedrawSize(200, 100)], run.Drawn);
        Assert.Empty(run.Shown);

        run.FinishDrawing(0);
        Assert.Equal(["200x100"], run.Shown);
    }

    [Fact]
    public void Request_ForTheSameSizeDoesNotStartOver()
    {
        var run = new Run();

        run.Redraw.Request(new RedrawSize(200, 100));
        run.Redraw.Request(new RedrawSize(200, 100));
        run.FinishWait(0);
        run.Redraw.Request(new RedrawSize(200, 100));
        run.FinishDrawing(0);
        run.Redraw.Request(new RedrawSize(200, 100));

        Assert.Single(run.Waits);
        Assert.Equal(["200x100"], run.Shown);
    }

    [Fact]
    public void FurtherZooming_DropsTheWait()
    {
        var run = new Run();

        run.Redraw.Request(new RedrawSize(200, 100));
        run.Redraw.Request(new RedrawSize(300, 150));
        run.FinishWait(0);
        run.FinishWait(1);
        run.FinishDrawing(0);

        Assert.Equal([new RedrawSize(300, 150)], run.Drawn);
        Assert.Equal(["300x150"], run.Shown);
    }

    [Fact]
    public void FurtherZooming_CancelsTheDrawingAndIgnoresItsResult()
    {
        var run = new Run();

        run.Redraw.Request(new RedrawSize(200, 100));
        run.FinishWait(0);
        run.Redraw.Request(new RedrawSize(300, 150));

        Assert.True(run.DrawingWasCancelled(0));
        run.FinishDrawing(0);
        Assert.Empty(run.Shown);

        run.FinishWait(1);
        run.FinishDrawing(1);
        Assert.Equal(["300x150"], run.Shown);
    }

    [Fact]
    public void FurtherZooming_LeavesTheLastPictureUpUntilTheNextIsReady()
    {
        var run = new Run();
        run.ShowAt(new RedrawSize(200, 100));

        run.Redraw.Request(new RedrawSize(300, 150));
        Assert.Equal(["200x100"], run.Shown);

        run.FinishWait(1);
        run.FinishDrawing(1);
        Assert.Equal(["200x100", "300x150"], run.Shown);
    }

    [Fact]
    public void ZoomingBackToTheShownSize_DrawsNothing()
    {
        var run = new Run();
        run.ShowAt(new RedrawSize(200, 100));

        run.Redraw.Request(new RedrawSize(300, 150));
        run.Redraw.Request(new RedrawSize(200, 100));
        run.FinishWait(1);

        Assert.Single(run.Drawn);
        Assert.Equal(["200x100"], run.Shown);
    }

    [Fact]
    public void ZoomingOutToTheOriginal_ShowsItRightAway()
    {
        var run = new Run();
        run.ShowAt(new RedrawSize(200, 100));

        run.Redraw.Request(null);

        Assert.Equal(["200x100", null], run.Shown);
    }

    [Fact]
    public void Reset_DropsThePictureAndAnyWork()
    {
        var run = new Run();
        run.ShowAt(new RedrawSize(200, 100));
        run.Redraw.Request(new RedrawSize(300, 150));
        run.FinishWait(1);

        run.Redraw.Reset();
        run.FinishDrawing(1);
        Assert.Equal(["200x100", null], run.Shown);

        run.Redraw.Request(new RedrawSize(300, 150));
        Assert.Equal(3, run.Waits.Count);
    }

    [Fact]
    public void Reset_WithNothingShownDoesNotTouchTheView()
    {
        var run = new Run();
        run.Redraw.Reset();
        run.Redraw.Request(null);
        Assert.Empty(run.Shown);
    }

    [Fact]
    public void FailedDrawing_LeavesThePictureAndTheNextZoomTriesAgain()
    {
        var run = new Run();
        run.ShowAt(new RedrawSize(200, 100));

        run.Redraw.Request(new RedrawSize(300, 150));
        run.FinishWait(1);
        run.FailDrawing(1);
        Assert.Equal(["200x100"], run.Shown);

        run.Redraw.Request(new RedrawSize(400, 200));
        run.FinishWait(2);
        run.FinishDrawing(2);
        Assert.Equal(["200x100", "400x200"], run.Shown);
    }

    // Every wait and drawing finishes when the test says so.
    private sealed class Run
    {
        private readonly List<TaskCompletionSource> _waits = [];
        private readonly List<(TaskCompletionSource<string> Result, CancellationToken Cancellation)> _drawings = [];

        public Run()
            => Redraw = new ZoomRedraw<string>(
                (size, cancellation) =>
                {
                    Drawn.Add(size);
                    _drawings.Add((new TaskCompletionSource<string>(), cancellation));
                    return _drawings[^1].Result.Task;
                },
                Shown.Add,
                (time, cancellation) =>
                {
                    Waits.Add(time);
                    var wait = new TaskCompletionSource();
                    cancellation.Register(() => wait.TrySetCanceled(cancellation));
                    _waits.Add(wait);
                    return wait.Task;
                });

        public ZoomRedraw<string> Redraw { get; }
        public List<TimeSpan> Waits { get; } = [];
        public List<RedrawSize> Drawn { get; } = [];
        public List<string?> Shown { get; } = [];

        public void FinishWait(int index) => _waits[index].TrySetResult();
        public void FinishDrawing(int index) => _drawings[index].Result.SetResult($"{Drawn[index].Width}x{Drawn[index].Height}");
        public void FailDrawing(int index) => _drawings[index].Result.SetException(new InvalidOperationException("no"));
        public bool DrawingWasCancelled(int index) => _drawings[index].Cancellation.IsCancellationRequested;

        public void ShowAt(RedrawSize size)
        {
            Redraw.Request(size);
            FinishWait(0);
            FinishDrawing(0);
        }
    }
}
