namespace Images.Services;

/// <summary>
/// Runs work on its own STA thread. Shell COM objects such as the Recycle Bin's file operation
/// want an STA, and the window's own thread must stay free to draw.
/// </summary>
internal static class StaWork
{
    public static Task<T> Run<T>(Func<T> work, string name)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                result.TrySetResult(work());
            }
            catch (Exception ex)
            {
                // Handed to the awaiting caller, which sees it as if the work had run there.
                result.TrySetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = name
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return result.Task;
    }
}
