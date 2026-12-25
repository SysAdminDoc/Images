using System.IO;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <summary>
/// Reads the words in catalogued photos with Windows OCR, in the background and only while the
/// user has it turned on, so the catalog can find a photo by its text. A photo whose size and
/// modified time haven't changed since it was read is skipped.
/// </summary>
public sealed class PhotoTextIndexer
{
    public static PhotoTextIndexer Shared { get; } = new(
        () => new CatalogService(),
        OcrService.ReadFileLines,
        () => new OcrService().IsAvailable());

    private static readonly ILogger Log = Images.Services.Log.Get(nameof(PhotoTextIndexer));

    private readonly Func<CatalogService> _openCatalog;
    private readonly Func<string, CancellationToken, IReadOnlyList<string>?> _readLines;
    private readonly Func<bool> _ocrAvailable;
    private readonly object _gate = new();
    private CancellationTokenSource? _stop;
    private Task _run = Task.CompletedTask;
    private TaskCompletionSource? _resume;

    internal PhotoTextIndexer(
        Func<CatalogService> openCatalog,
        Func<string, CancellationToken, IReadOnlyList<string>?> readLines,
        Func<bool> ocrAvailable)
    {
        _openCatalog = openCatalog;
        _readLines = readLines;
        _ocrAvailable = ocrAvailable;
    }

    /// <summary>Raised on a worker thread whenever progress or state changes.</summary>
    public event EventHandler? StateChanged;

    public bool IsRunning { get; private set; }
    public bool IsPaused { get; private set; }
    public bool OcrMissing { get; private set; }
    public int Done { get; private set; }
    public int Total { get; private set; }

    /// <summary>Online-only photos the last run didn't download. They are read on a later run, once they are on this PC.</summary>
    public int LeftInCloud { get; private set; }

    /// <summary>Starts reading, or returns the run already going.</summary>
    public Task Start()
    {
        lock (_gate)
        {
            if (IsRunning)
                return _run;

            _stop = new CancellationTokenSource();
            IsRunning = true;
            IsPaused = false;
            _resume = null;
            var token = _stop.Token;
            _run = Task.Run(() => RunAsync(token));
            return _run;
        }
    }

    public void Pause()
    {
        lock (_gate)
        {
            if (!IsRunning || IsPaused)
                return;
            IsPaused = true;
            _resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        Raise();
    }

    public void Resume()
    {
        TaskCompletionSource? resume;
        lock (_gate)
        {
            if (!IsPaused)
                return;
            IsPaused = false;
            resume = _resume;
            _resume = null;
        }
        resume?.TrySetResult();
        Raise();
    }

    /// <summary>Stops reading. Text read so far stays searchable.</summary>
    public Task Stop()
    {
        Task run;
        lock (_gate)
        {
            _stop?.Cancel();
            _resume?.TrySetCanceled();
            run = _run;
        }
        return run;
    }

    private async Task RunAsync(CancellationToken token)
    {
        try
        {
            Done = 0;
            Total = 0;
            LeftInCloud = 0;
            OcrMissing = !_ocrAvailable();
            if (OcrMissing)
                return;

            var catalog = _openCatalog();
            var pending = catalog.GetTextIndexCandidates();
            Total = pending.Count;
            Raise();
            foreach (var file in pending)
            {
                Task? paused;
                lock (_gate)
                    paused = _resume?.Task;
                if (paused is not null)
                    await paused.WaitAsync(token).ConfigureAwait(false);

                token.ThrowIfCancellationRequested();
                if (CloudFileState.IsOnlineOnly(file.Path))
                {
                    LeftInCloud++;
                    Done++;
                    Raise();
                    continue;
                }

                var lines = _readLines(file.Path, token);
                token.ThrowIfCancellationRequested();
                catalog.StoreRecognizedText(file, lines is null ? null : string.Join('\n', lines));
                Done++;
                Raise();
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Log.LogWarning(ex, "Reading text in photos stopped");
        }
        finally
        {
            lock (_gate)
            {
                IsRunning = false;
                IsPaused = false;
                _resume = null;
                _stop?.Dispose();
                _stop = null;
            }
            Raise();
        }
    }

    private void Raise() => StateChanged?.Invoke(this, EventArgs.Empty);
}
