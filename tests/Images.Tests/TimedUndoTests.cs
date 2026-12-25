using System.Threading;
using System.Windows.Threading;
using Images.ViewModels;

namespace Images.Tests;

public sealed class TimedUndoTests
{
    [Fact]
    public void DefaultWindow_IsTenSeconds()
        => RunOnSta(() => Assert.Equal(TimeSpan.FromSeconds(10), new TimedUndo().Window));

    [Fact]
    public void Undo_RunsTheOfferedActionOnceAndNotTheCommit()
    {
        RunOnSta(() =>
        {
            var undo = new TimedUndo();
            var undone = 0;
            var committed = 0;
            Assert.False(undo.IsAvailable);
            Assert.False(undo.UndoCommand.CanExecute(null));

            undo.Offer(() => undone++, () => committed++);

            Assert.True(undo.IsAvailable);
            Assert.True(undo.UndoCommand.CanExecute(null));
            undo.UndoCommand.Execute(null);
            undo.Undo();

            Assert.Equal(1, undone);
            Assert.Equal(0, committed);
            Assert.False(undo.IsAvailable);
        });
    }

    [Fact]
    public void Expire_RunsTheCommitAndEndsTheOffer()
    {
        RunOnSta(() =>
        {
            var undo = new TimedUndo();
            var undone = 0;
            var committed = 0;
            undo.Offer(() => undone++, () => committed++);

            undo.Expire();
            undo.Expire();
            undo.Undo();

            Assert.Equal(0, undone);
            Assert.Equal(1, committed);
            Assert.False(undo.IsAvailable);
        });
    }

    [Fact]
    public void ANewOffer_EndsThePreviousOne()
    {
        RunOnSta(() =>
        {
            var undo = new TimedUndo();
            var firstCommitted = false;
            var secondUndone = false;
            undo.Offer(() => { }, () => firstCommitted = true);

            undo.Offer(() => secondUndone = true);
            undo.Undo();

            Assert.True(firstCommitted);
            Assert.True(secondUndone);
        });
    }

    [Fact]
    public void TheOffer_EndsByItselfWhenTheWindowRunsOut()
    {
        RunOnSta(() =>
        {
            var undo = new TimedUndo(TimeSpan.FromMilliseconds(50));
            var committed = false;
            var changes = 0;
            undo.PropertyChanged += (_, e) =>
            {
                if (e.PropertyName == nameof(TimedUndo.IsAvailable))
                    changes++;
            };
            undo.Offer(() => { }, () => committed = true);

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
            while (undo.IsAvailable && DateTime.UtcNow < deadline)
                PumpFor(TimeSpan.FromMilliseconds(20));

            Assert.False(undo.IsAvailable);
            Assert.True(committed);
            Assert.Equal(2, changes);
        });
    }

    private static void PumpFor(TimeSpan interval)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = interval };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void RunOnSta(Action action)
    {
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                WindowThread.EndDispatcher();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (failure is not null)
            throw failure;
    }
}
