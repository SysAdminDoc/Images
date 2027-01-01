using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows.Threading;

namespace Images.Tests;

[Collection("WpfSmoke")]
public sealed class WindowThreadTests : IClassFixture<SettingsRestoreFixture>
{
    [Fact]
    public void AFailedOrStuckWindowTest_DoesNotStopTheNextOne()
    {
        var thrown = Assert.Throws<InvalidOperationException>(() => WindowThread.Run(() =>
        {
            _ = new MainWindow();
            throw new InvalidOperationException("Deliberate failure.");
        }));
        Assert.Equal("Deliberate failure.", thrown.Message);

        // One that never finishes is stopped with an error of its own instead of holding up the rest.
        var stuck = Record.Exception(() => OnWatchedThread(
            () => WindowThread.Run(() => new TaskCompletionSource().Task, TimeSpan.FromSeconds(2))));
        Assert.IsType<TimeoutException>(stuck);

        var ran = false;
        WindowThread.Run(async () =>
        {
            var window = new MainWindow();
            try
            {
                WindowThread.Arrange(window);
                await Dispatcher.Yield(DispatcherPriority.Background);
                ran = ((System.Windows.FrameworkElement)window.Content).ActualWidth > 0;
            }
            finally
            {
                window.Close();
            }
        });
        Assert.True(ran);
    }

    // Fails here instead of hanging the whole run if the helper itself never returns.
    private static void OnWatchedThread(Action action)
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
        })
        {
            IsBackground = true,
        };
        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(60)), "The window test helper never returned.");
        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
