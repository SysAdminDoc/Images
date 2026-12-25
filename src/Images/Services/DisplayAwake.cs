using System.Runtime.InteropServices;

namespace Images.Services;

/// <summary>
/// Tells Windows the display is in use, so its idle timer doesn't blank the screen in the middle
/// of a slideshow. The request belongs to the calling thread: hold and release it from the same
/// one (the UI thread), and it ends with the thread whatever happens.
/// </summary>
public sealed class DisplayAwake
{
    internal const uint Continuous = 0x80000000;
    internal const uint DisplayRequired = 0x00000002;

    private readonly Func<uint, uint> _setState;

    /// <param name="setState">The power call, replaced in tests.</param>
    public DisplayAwake(Func<uint, uint>? setState = null)
    {
        _setState = setState ?? SetThreadExecutionState;
    }

    public bool IsHeld { get; private set; }

    public void Hold()
    {
        if (IsHeld) return;
        IsHeld = true;
        _setState(Continuous | DisplayRequired);
    }

    public void Release()
    {
        if (!IsHeld) return;
        IsHeld = false;
        _setState(Continuous);
    }

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint SetThreadExecutionState(uint flags);
}
