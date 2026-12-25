using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace Images.Tests;

/// <summary>
/// Runs a window test on a thread that can own a window, with the app theme loaded and awaits
/// resuming there. Every window test goes through here, so a failed or stuck one ends the same way.
/// </summary>
internal static class WindowThread
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(3);

    public static void Run(Action body, TimeSpan? timeout = null)
        => Run(() =>
        {
            body();
            return Task.CompletedTask;
        }, timeout);

    public static void Run(Func<Task> body, TimeSpan? timeout = null)
    {
        Exception? failure = null;
        Dispatcher? dispatcher = null;
        var thread = new Thread(() =>
        {
            Application? createdApplication = null;
            try
            {
                dispatcher = Dispatcher.CurrentDispatcher;
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
                var application = Application.Current
                    ?? (createdApplication = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown });
                application.Resources.MergedDictionaries.Clear();
                application.Resources.MergedDictionaries.Add(
                    (ResourceDictionary)Application.LoadComponent(new Uri("/Images;component/Themes/DarkTheme.xaml", UriKind.Relative)));

                var task = body();
                if (!task.IsCompleted)
                {
                    var frame = new DispatcherFrame();
                    task.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default);
                    Dispatcher.PushFrame(frame);
                }

                // Not complete only when the run timed out and its dispatcher was shut down.
                if (task.IsCompleted)
                    task.GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
            finally
            {
                // Whatever happened above. This thread ends next, so the shutdown is never pumped to
                // its end and later tests go on using this Application. Pumping it would make every
                // later window throw "The Application object is being shut down".
                createdApplication?.Shutdown();
                EndDispatcher();
            }
        })
        {
            // A body stuck outside the dispatcher can't be stopped; it mustn't keep the run alive.
            IsBackground = true,
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        var limit = timeout ?? DefaultTimeout;
        if (!thread.Join(limit))
        {
            dispatcher?.BeginInvokeShutdown(DispatcherPriority.Send);
            throw new TimeoutException($"The window test did not finish within {limit.TotalSeconds:0} seconds.");
        }

        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }

    /// <summary>
    /// Shuts the calling thread's dispatcher down; every test thread that may have one calls this
    /// last. At process exit WPF asks each dispatcher still running on an ended thread to clear its
    /// weak events and waits up to 300 ms for an answer that never comes, so a few hundred test
    /// threads left that way kept the test process from exiting before the runner forced it out.
    /// The dispatcher of the shared Application stays up, since later tests keep using it.
    /// </summary>
    public static void EndDispatcher()
    {
        var dispatcher = Dispatcher.FromThread(Thread.CurrentThread);
        if (dispatcher is null || dispatcher.HasShutdownStarted || ReferenceEquals(Application.Current?.Dispatcher, dispatcher))
            return;
        dispatcher.InvokeShutdown();
    }

    /// <summary>Lays a window's content out without showing the window.</summary>
    public static void Arrange(Window window)
    {
        var content = (FrameworkElement)window.Content;
        var size = new Size(window.Width, window.Height);
        content.Measure(size);
        content.Arrange(new Rect(size));
        content.UpdateLayout();
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
        content.UpdateLayout();
    }

    public static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T match)
                yield return match;
            foreach (var nested in Descendants<T>(child))
                yield return nested;
        }
    }
}
