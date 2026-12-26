namespace Images.Services;

/// <summary>
/// Progress for a window that shows the result when the work ends. Progress&lt;T&gt; posts each report
/// to the UI thread, and a post can land after the result is shown. It then puts "2 of 2" back over
/// the result, and where setting a status expires an Undo offer, it takes the Undo away. Call
/// <see cref="Finish"/> once the work has ended; reports that arrive after that are dropped.
/// </summary>
public sealed class UiProgress<T> : IProgress<T>
{
    private readonly IProgress<T> _inner;

    // Set and read on the UI thread only: Finish runs there, and so does every posted report.
    private bool _finished;

    public UiProgress(Action<T> handler)
        => _inner = new Progress<T>(value =>
        {
            if (!_finished)
                handler(value);
        });

    public void Report(T value) => _inner.Report(value);

    public void Finish() => _finished = true;
}
