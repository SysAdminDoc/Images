using System.Windows.Input;
using System.Windows.Threading;

namespace Images.ViewModels;

/// <summary>
/// One Undo for the last action, offered for a short while, the way the main window's toast does.
/// A window shows it as a single Undo button beside its status line.
/// </summary>
public sealed class TimedUndo : ObservableObject
{
    public static readonly TimeSpan DefaultWindow = TimeSpan.FromSeconds(10);

    private readonly DispatcherTimer _timer;
    private readonly RelayCommand _undoCommand;
    private Action? _undo;
    private Action? _commit;

    public TimedUndo(TimeSpan? window = null)
    {
        _timer = new DispatcherTimer { Interval = window ?? DefaultWindow };
        _timer.Tick += (_, _) => Expire();
        _undoCommand = new RelayCommand(Undo, () => IsAvailable);
    }

    public TimeSpan Window => _timer.Interval;

    public bool IsAvailable => _undo is not null;

    public ICommand UndoCommand => _undoCommand;

    /// <summary>
    /// Offers <paramref name="undo"/> until the window ends. <paramref name="commit"/> runs instead
    /// when the offer lapses: when time is up, when another action takes its place, or on
    /// <see cref="Expire"/>.
    /// </summary>
    public void Offer(Action undo, Action? commit = null)
    {
        ArgumentNullException.ThrowIfNull(undo);
        Expire();
        _undo = undo;
        _commit = commit;
        _timer.Start();
        Raise(nameof(IsAvailable));
        _undoCommand.Raise();
    }

    public void Undo()
    {
        var undo = _undo;
        Reset();
        undo?.Invoke();
    }

    /// <summary>Ends the offer now and runs its commit step. Windows call this when they close.</summary>
    public void Expire()
    {
        var commit = _commit;
        Reset();
        commit?.Invoke();
    }

    private void Reset()
    {
        _timer.Stop();
        var wasAvailable = _undo is not null;
        _undo = null;
        _commit = null;
        if (!wasAvailable)
            return;

        Raise(nameof(IsAvailable));
        _undoCommand.Raise();
    }
}
