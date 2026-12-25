using System.Windows.Input;
using System.Windows.Threading;
using Images.Localization;
using Images.Services;
using Microsoft.Extensions.Logging;

namespace Images.ViewModels;

/// <summary>How the slideshow asks the viewer to move on.</summary>
public enum SlideshowStep
{
    /// <summary>Back to the first picture, when the slideshow starts over.</summary>
    First,

    /// <summary>The picture after the current one.</summary>
    Next,

    /// <summary>A picture picked at random by shuffle.</summary>
    ToIndex,
}

/// <summary>
/// V30-33 / V110-09: the slideshow's state, timer and stepping, moved out of MainViewModel. The
/// viewer does the moving: the controller asks it for the folder position and hands it a step.
/// </summary>
public sealed class SlideshowController : ObservableObject, IDisposable
{
    private static readonly ILogger _log = Log.Get(nameof(SlideshowController));

    private readonly Dispatcher _uiDispatcher;
    private readonly Func<bool> _isDisposed;
    private readonly Func<bool> _isBusy;
    private readonly Action _beforeStep;
    private readonly Func<(int Count, int CurrentIndex)> _position;
    private readonly Func<SlideshowStep, int, Task<bool>> _move;
    private readonly Action<string> _toast;
    private readonly DisplayAwake _display;
    private DispatcherTimer? _timer;
    private Random? _random;
    private bool _hoverPaused;
    private bool _isActive;
    private bool _isPaused;
    private int _intervalSeconds = 5;
    private bool _shuffle;
    private bool _loop = true;

    /// <param name="isBusy">True while a write or decode is in flight; a tick then waits for the next one.</param>
    /// <param name="beforeStep">Runs before every step (a pending rename is committed first).</param>
    /// <param name="position">How many pictures there are and which one is showing.</param>
    /// <param name="move">Moves to the step's picture and loads it; false when the move didn't happen.</param>
    /// <param name="display">Keeps the screen on while the slideshow plays.</param>
    public SlideshowController(
        Dispatcher uiDispatcher,
        Func<bool> isDisposed,
        Func<bool> isBusy,
        Action beforeStep,
        Func<(int Count, int CurrentIndex)> position,
        Func<SlideshowStep, int, Task<bool>> move,
        Action<string> toast,
        DisplayAwake? display = null)
    {
        _uiDispatcher = uiDispatcher ?? throw new ArgumentNullException(nameof(uiDispatcher));
        _isDisposed = isDisposed ?? throw new ArgumentNullException(nameof(isDisposed));
        _isBusy = isBusy ?? throw new ArgumentNullException(nameof(isBusy));
        _beforeStep = beforeStep ?? throw new ArgumentNullException(nameof(beforeStep));
        _position = position ?? throw new ArgumentNullException(nameof(position));
        _move = move ?? throw new ArgumentNullException(nameof(move));
        _toast = toast ?? throw new ArgumentNullException(nameof(toast));
        _display = display ?? new DisplayAwake();
    }

    public bool IsActive
    {
        get => _isActive;
        private set
        {
            if (Set(ref _isActive, value))
            {
                Raise(nameof(StatusText));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool IsPaused
    {
        get => _isPaused;
        private set
        {
            if (Set(ref _isPaused, value))
                Raise(nameof(StatusText));
        }
    }

    public int IntervalSeconds
    {
        get => _intervalSeconds;
        set
        {
            if (value < 1) value = 1;
            if (value > 60) value = 60;
            if (Set(ref _intervalSeconds, value))
            {
                Raise(nameof(StatusText));
                if (IsActive && !IsPaused)
                    RestartTimer();
            }
        }
    }

    public bool Shuffle
    {
        get => _shuffle;
        set => Set(ref _shuffle, value);
    }

    public bool Loop
    {
        get => _loop;
        set => Set(ref _loop, value);
    }

    public string StatusText => IsActive
        ? (IsPaused
            ? Strings.Slideshow_Paused
            : string.Format(Strings.Slideshow_Playing, IntervalSeconds))
        : "";

    internal bool IsTimerRunning => _timer?.IsEnabled == true;

    public void Start()
    {
        IsActive = true;
        IsPaused = false;
        _hoverPaused = false;
        _random = Shuffle ? new Random() : null;
        RestartTimer();
        _display.Hold();
        _toast(Strings.MainToastSlideshowStarted);
    }

    public void Stop(bool showToast)
    {
        if (!IsActive) return;
        _timer?.Stop();
        _timer = null;
        _display.Release();
        IsActive = false;
        IsPaused = false;
        _hoverPaused = false;
        _random = null;
        if (showToast)
            _toast(Strings.MainToastSlideshowStopped);
    }

    public void PauseResume()
    {
        if (!IsActive) return;
        IsPaused = !IsPaused;
        if (IsPaused)
        {
            _timer?.Stop();
            _display.Release();
            _toast(Strings.MainToastSlideshowPaused);
        }
        else
        {
            RestartTimer();
            _display.Hold();
            _toast(Strings.MainToastSlideshowResumed);
        }
    }

    /// <summary>
    /// Pauses the timer while the mouse is over the slideshow chip. Leaving resumes it only when
    /// the hover made the pause.
    /// </summary>
    public void HoverPause()
    {
        if (!IsActive || IsPaused) return;
        _hoverPaused = true;
        _timer?.Stop();
    }

    public void HoverResume()
    {
        if (!IsActive || !_hoverPaused) return;
        _hoverPaused = false;
        if (!IsPaused)
            RestartTimer();
    }

    public void ToggleShuffle()
    {
        Shuffle = !Shuffle;
        _random = Shuffle ? new Random() : null;
        _toast(Shuffle ? Strings.MainToastSlideshowShuffleOn : Strings.MainToastSlideshowShuffleOff);
    }

    /// <summary>Starts the wait for the next picture over, after someone moved by hand.</summary>
    public void RestartCountdown() => RestartTimer();

    public void Dispose()
    {
        _timer?.Stop();
        _timer = null;
        _display.Release();
    }

    private void RestartTimer()
    {
        if (_timer is not null)
        {
            _timer.Stop();
            _timer.Interval = TimeSpan.FromSeconds(_intervalSeconds);
        }
        else
        {
            _timer = new DispatcherTimer(DispatcherPriority.Background, _uiDispatcher)
            {
                Interval = TimeSpan.FromSeconds(_intervalSeconds)
            };
            _timer.Tick += OnTick;
        }

        _timer.Start();
    }

    private async void OnTick(object? sender, EventArgs e) => await TickAsync();

    /// <summary>One timer tick: moves to the next picture, starts over or stops at the end.</summary>
    internal async Task TickAsync()
    {
        if (_isDisposed() || !IsActive || IsPaused)
            return;

        // Timers keep pumping during modal dialogs and awaited operations. If a
        // write/decode is in flight, advancing the navigator now desyncs the
        // position chip from the displayed image (LoadCurrent... early-returns
        // when busy) and can make DeleteCurrent remove the wrong entry. Skip
        // this tick and try again on the next.
        if (_isBusy())
        {
            _timer?.Start();
            return;
        }

        _timer?.Stop();

        try
        {
            _beforeStep();

            var (count, current) = _position();
            if (count == 0 || current < 0)
            {
                Stop(showToast: false);
                return;
            }

            if (count == 1)
            {
                if (!Loop)
                    Stop(showToast: true);
                return;
            }

            bool moved;
            if (Shuffle && _random is not null)
            {
                var nextIndex = _random.Next(count);
                while (nextIndex == current)
                    nextIndex = _random.Next(count);
                moved = await _move(SlideshowStep.ToIndex, nextIndex);
            }
            else if (current >= count - 1)
            {
                if (!Loop)
                {
                    Stop(showToast: true);
                    return;
                }

                moved = await _move(SlideshowStep.First, 0);
            }
            else
            {
                moved = await _move(SlideshowStep.Next, current + 1);
            }

            if (!moved)
            {
                Stop(showToast: false);
                return;
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Slideshow tick failed");
        }

        if (IsActive && !IsPaused)
            _timer?.Start();
    }
}
