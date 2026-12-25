using System.IO;
using System.Windows.Media.Imaging;
using ImageMagick;
using Images.Localization;
using Images.Services;
using Microsoft.Extensions.Logging;

namespace Images.ViewModels;

/// <summary>Runs one G'MIC filter; <see cref="GmicRuntime.Run"/> outside tests.</summary>
internal delegate GmicRunResult GmicRunner(
    string? gmicPath,
    GmicFilter filter,
    IReadOnlyList<double> values,
    string inputPng,
    string outputPng,
    double scale,
    TimeSpan limit,
    CancellationToken cancellationToken);

/// <summary>
/// V70-02: the work behind the G'MIC window for one picture. Previews run on a copy of the
/// picture with its edits, shrunk to <see cref="PreviewEdge"/> pixels, so they come back in about
/// a second; Apply exports the picture again, runs the filter at full size and adds the result
/// as a kept-result <c>filter</c> step, the same kind an 8BF filter adds.
/// </summary>
internal sealed class GmicFilterSession : IDisposable
{
    internal const int PreviewEdge = 1024;
    private static readonly TimeSpan PreviewLimit = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ApplyLimit = TimeSpan.FromMinutes(10);
    private static readonly ILogger LogSink = Log.Get(nameof(GmicFilterSession));

    private readonly string _imagePath;
    private readonly NonDestructiveEditService _editStack;
    private readonly Func<string?> _gmicPath;
    private readonly GmicRunner _run;
    private readonly string? _resultFolder;
    private readonly string _work;
    private readonly SemaphoreSlim _previewGate = new(1, 1);
    private readonly CancellationTokenSource _closing = new();
    private (string Path, double Scale)? _previewInput;

    /// <summary>Canceled when the session ends; hand it to <see cref="WarmUp"/>.</summary>
    public CancellationToken Closing => _closing.Token;

    public GmicFilterSession(
        string imagePath,
        NonDestructiveEditService editStack,
        Func<string?> gmicPath,
        string? resultFolder,
        GmicRunner? run = null)
    {
        _imagePath = imagePath;
        _editStack = editStack;
        _gmicPath = gmicPath;
        _resultFolder = resultFolder;
        _run = run ?? GmicRuntime.Run;
        _work = Path.Combine(Path.GetTempPath(), "Images", "gmic-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_work);
    }

    /// <summary>Raised on the caller's thread after a filter joins the edit stack.</summary>
    public event Action? Applied;

    /// <summary>
    /// Starts the shrunk copy while the window checks gmic.exe, so the first preview doesn't wait
    /// for a full-size export. A failure here is left for that preview to report.
    /// </summary>
    public void WarmUp(CancellationToken cancellationToken)
        => _ = Task.Run(async () =>
        {
            try
            {
                await PreviewInputAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MagickException or InvalidOperationException or OperationCanceledException or ObjectDisposedException)
            {
                LogSink.LogDebug(ex, "The G'MIC preview copy wasn't made ahead of time");
            }
        }, CancellationToken.None);

    public async Task<GmicPreview> PreviewAsync(GmicFilter filter, double[] values, CancellationToken cancellationToken)
    {
        string input;
        double scale;
        try
        {
            (input, scale) = await PreviewInputAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MagickException or InvalidOperationException)
        {
            return new GmicPreview(null, new GmicRunResult(GmicRunStatus.Failed, ex.Message));
        }

        var output = Path.Combine(_work, "preview-" + Guid.NewGuid().ToString("N") + ".png");
        try
        {
            return await Task.Run(() =>
            {
                var result = _run(_gmicPath(), filter, values, input, output, scale, PreviewLimit, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                return new GmicPreview(result.Status == GmicRunStatus.Done ? LoadFrozen(output) : null, result);
            }, cancellationToken);
        }
        finally
        {
            TryDelete(output);
        }
    }

    public async Task<GmicRunResult> ApplyAsync(GmicFilter filter, double[] values, CancellationToken cancellationToken)
    {
        if (!File.Exists(_imagePath) || _resultFolder is null)
            return new GmicRunResult(GmicRunStatus.Failed, Strings.MainToastEffectsUnavailable);

        var input = Path.Combine(_work, "apply-input.png");
        var output = Path.Combine(_work, "apply-output.png");
        try
        {
            var export = await Task.Run(() => _editStack.Export(_imagePath, input, cancellationToken: cancellationToken), cancellationToken);
            if (!export.Success)
                return new GmicRunResult(GmicRunStatus.Failed, export.Message);

            var result = await Task.Run(() => _run(_gmicPath(), filter, values, export.OutputPath, output, 1, ApplyLimit, cancellationToken), cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            if (result.Status != GmicRunStatus.Done)
                return result;

            var name = Guid.NewGuid().ToString("N") + ".png";
            File.Move(output, Path.Combine(_resultFolder, name));
            var added = _editStack.AppendOperation(
                _imagePath,
                FilterPluginService.OperationKind,
                GmicRuntime.ToEditParameters(filter, values, name),
                Strings.Format(nameof(Strings.GmicStepLabelFormat), filter.Title));
            if (!added.Success)
                return new GmicRunResult(GmicRunStatus.Failed, added.Message);

            // The next preview starts from the picture with this step on it.
            await _previewGate.WaitAsync(CancellationToken.None);
            try
            {
                if (_previewInput is { } old)
                    TryDelete(old.Path);
                _previewInput = null;
            }
            finally
            {
                _previewGate.Release();
            }

            Applied?.Invoke();
            return result;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogSink.LogWarning(ex, "The G'MIC filter {Filter} could not be applied to {Path}", filter.Id, _imagePath);
            return new GmicRunResult(GmicRunStatus.Failed, ex.Message);
        }
        finally
        {
            TryDelete(input);
            TryDelete(output);
        }
    }

    public void Dispose()
    {
        _closing.Cancel();
        try
        {
            Directory.Delete(_work, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogSink.LogDebug(ex, "Could not remove the G'MIC work folder {Folder}", _work);
        }
    }

    /// <summary>The picture with its edits, shrunk once for every preview until a filter is applied.</summary>
    private async Task<(string Path, double Scale)> PreviewInputAsync(CancellationToken cancellationToken)
    {
        await _previewGate.WaitAsync(cancellationToken);
        try
        {
            if (_previewInput is { } ready && File.Exists(ready.Path))
                return ready;

            var prepared = await Task.Run(() =>
            {
                var full = Path.Combine(_work, "preview-source.png");
                var export = _editStack.Export(_imagePath, full, cancellationToken: cancellationToken);
                if (!export.Success)
                    throw new InvalidOperationException(export.Message);

                var target = Path.Combine(_work, "preview-input-" + Guid.NewGuid().ToString("N") + ".png");
                using (var image = MagickSafeReader.Read(export.OutputPath))
                {
                    var width = image.Width;
                    if (Math.Max(image.Width, image.Height) > PreviewEdge)
                        image.Resize(new MagickGeometry(PreviewEdge, PreviewEdge));
                    var scale = width == 0 ? 1 : (double)image.Width / width;
                    image.Write(target, MagickFormat.Png);
                    TryDelete(export.OutputPath);
                    return (target, scale);
                }
            }, cancellationToken);
            _previewInput = prepared;
            return prepared;
        }
        finally
        {
            _previewGate.Release();
        }
    }

    private static BitmapSource LoadFrozen(string path)
    {
        using var stream = File.OpenRead(path);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            LogSink.LogDebug(ex, "Could not remove {Path}", path);
        }
    }
}
