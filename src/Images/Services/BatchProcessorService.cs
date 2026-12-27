using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Security;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using ImageMagick;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

public static class BatchOperationKinds
{
    public const string Resize = "resize";
    public const string Rotate = "rotate";
    public const string FlipHorizontal = "flip-horizontal";
    public const string FlipVertical = "flip-vertical";
    public const string StripMetadata = "strip-metadata";
    public const string RenamePattern = "rename-pattern";
    public const string ExportCopy = "export-copy";
    public const string Script = "script";
}

public sealed record BatchOperationStep(
    string Kind,
    IReadOnlyDictionary<string, string> Parameters);

public sealed record BatchProcessorPreset(
    string Name,
    string Extension,
    int Quality,
    int MaxWidth,
    int MaxHeight,
    IReadOnlyList<BatchOperationStep>? Operations = null)
{
    public static IReadOnlyList<BatchProcessorPreset> Defaults { get; } =
    [
        new(Strings.BatchPresetJpegWebCopy, ".jpg", 88, 2400, 2400),
        new(Strings.BatchPresetPngArchiveCopy, ".png", 92, 0, 0),
        new(Strings.BatchPresetWebpBalanced, ".webp", 82, 2400, 2400)
    ];

    public override string ToString() => Name;
}

public sealed record BatchPreviewItem(
    string SourcePath,
    string FileName,
    string OutputPath,
    string Format,
    string OriginalDimensions,
    string OutputDimensions,
    string SizeText,
    string EstimatedOutputSizeText,
    string DeltaText,
    string WarningsText,
    string StatusText)
{
    public override string ToString() => $"{FileName}, {StatusText}";
}

public sealed record BatchPreviewResult(
    IReadOnlyList<BatchPreviewItem> Items,
    int FailedCount);

public sealed record BatchRunResult(
    IReadOnlyList<MacroRunItemResult> Items)
{
    public int SuccessCount => Items.Count(item => item.Success);
    public int FailedCount => Items.Count - SuccessCount;

    /// <summary>The run was stopped partway; <see cref="Items"/> lists the files finished before it stopped.</summary>
    public bool Canceled { get; init; }
}

public sealed record BatchProgressUpdate(
    int CompletedCount,
    int TotalCount,
    string FileName,
    bool Success,
    string? Error);

public sealed class BatchProcessorService
{
    public const int MaxImportedOperations = 128;
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(BatchProcessorService));
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.General)
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private ScriptActionService? _scripts;
    private readonly Func<string, MagickImage> _readSource;

    /// <param name="scripts">Runs the C# script steps; made on first use when null.</param>
    /// <param name="readSource">
    /// Reads each source picture for <see cref="Run"/> and <see cref="RunAsync"/>; null reads it here
    /// with <see cref="ReadSource"/>. Watch folders read in the decode host instead (V140-252).
    /// </param>
    public BatchProcessorService(ScriptActionService? scripts = null, Func<string, MagickImage>? readSource = null)
    {
        _scripts = scripts;
        _readSource = readSource ?? ReadSource;
    }

    /// <summary>Runs the C# script steps. Made on first use, since most presets have none.</summary>
    public ScriptActionService Scripts => _scripts ??= new ScriptActionService(SettingsService.Instance);

    public static string SerializePreset(BatchProcessorPreset preset)
        => JsonSerializer.Serialize(NormalizePreset(preset), JsonOptions);

    public static BatchProcessorPreset ParsePreset(string json)
    {
        var preset = JsonSerializer.Deserialize<BatchProcessorPreset>(json, JsonOptions)
            ?? throw new JsonException(Strings.BatchPresetJsonEmpty);
        if (preset.Operations?.Count > MaxImportedOperations)
            throw new JsonException(Strings.Format(nameof(Strings.BatchPresetOperationLimitFormat), MaxImportedOperations));
        return NormalizePreset(preset);
    }

    public static BatchProcessorPreset NormalizePreset(BatchProcessorPreset preset)
    {
        var extension = RenameService.NormalizeExtension(preset.Extension);
        if (string.IsNullOrWhiteSpace(extension) || ImageExportService.TryResolveFormat(extension) is null)
            extension = ".png";

        var quality = Math.Clamp(preset.Quality, 1, 100);
        var maxWidth = Math.Max(0, preset.MaxWidth);
        var maxHeight = Math.Max(0, preset.MaxHeight);

        return preset with
        {
            Name = string.IsNullOrWhiteSpace(preset.Name) ? Strings.BatchPresetDefaultName : preset.Name.Trim(),
            Extension = extension,
            Quality = quality,
            MaxWidth = maxWidth,
            MaxHeight = maxHeight,
            Operations = NormalizeOperations(preset.Operations, extension, quality, maxWidth, maxHeight)
        };
    }

    public BatchPreviewResult BuildPreview(
        IEnumerable<string> sourcePaths,
        BatchProcessorPreset preset,
        string? outputFolder,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourcePaths);
        preset = NormalizePreset(preset);

        var failed = 0;
        var items = new List<BatchPreviewItem>();
        var paths = NormalizeSourcePaths(sourcePaths);
        // Mirror the real run's destination reservation so the preview's output names match what
        // Run() would actually write when several sources sanitize to the same stem.
        var reservedNames = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < paths.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = paths[index];
            try
            {
                var item = BuildPreviewItem(path, index + 1, preset, outputFolder, cancellationToken, reservedNames);
                items.Add(item);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or InvalidOperationException or NotSupportedException or MagickException)
            {
                failed++;
                Log.LogDebug(ex, "Could not preview batch item {Path}", path);
            }
        }

        return new BatchPreviewResult(items, failed);
    }

    public BatchRunResult Run(
        IEnumerable<string> sourcePaths,
        BatchProcessorPreset preset,
        string? outputFolder,
        bool dryRun,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourcePaths);
        preset = NormalizePreset(preset);

        var paths = NormalizeSourcePaths(sourcePaths);
        var results = new List<MacroRunItemResult>(paths.Count);
        using var scripts = OpenScripts(preset, dryRun);
        for (var index = 0; index < paths.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results.Add(RunOne(paths[index], index + 1, preset, outputFolder, dryRun, cancellationToken, scripts: scripts, readSource: _readSource));
        }

        return new BatchRunResult(results);
    }

    public async Task<BatchRunResult> RunAsync(
        IEnumerable<string> sourcePaths,
        BatchProcessorPreset preset,
        string? outputFolder,
        bool dryRun,
        int maxConcurrency = 0,
        IProgress<BatchProgressUpdate>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sourcePaths);
        preset = NormalizePreset(preset);

        var paths = NormalizeSourcePaths(sourcePaths);
        if (paths.Count == 0)
            return new BatchRunResult([]);

        var concurrency = maxConcurrency > 0
            ? maxConcurrency
            : Math.Max(1, Environment.ProcessorCount - 1);

        var results = new MacroRunItemResult[paths.Count];
        var completed = 0;
        var reservedNames = new ConcurrentDictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        using var semaphore = new SemaphoreSlim(concurrency, concurrency);
        using var scripts = OpenScripts(preset, dryRun);

        var tasks = new Task[paths.Count];
        for (var i = 0; i < paths.Count; i++)
        {
            var index = i;
            var path = paths[index];

            tasks[index] = Task.Run(async () =>
            {
                await semaphore.WaitAsync(cancellationToken);
                try
                {
                    var result = RunOne(path, index + 1, preset, outputFolder, dryRun, cancellationToken, reservedNames, scripts, _readSource);
                    results[index] = result;
                    var done = Interlocked.Increment(ref completed);
                    progress?.Report(new BatchProgressUpdate(
                        done,
                        paths.Count,
                        Path.GetFileName(path),
                        result.Success,
                        result.Error));
                }
                finally
                {
                    semaphore.Release();
                }
            }, cancellationToken);
        }

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Every task has ended by now. What finished is on disk, so it is listed, not dropped.
            return new BatchRunResult(CompactResults(results)) { Canceled = true };
        }

        return new BatchRunResult(CompactResults(results));
    }

    // Each script a preset uses compiles once and runs in one host for the whole batch. A preview
    // or a dry run opens none, so neither can run a script.
    private ScriptBatch? OpenScripts(BatchProcessorPreset preset, bool dryRun)
        => !dryRun && (preset.Operations ?? []).Any(operation => NormalizeKind(operation.Kind) == BatchOperationKinds.Script)
            ? Scripts.OpenBatch()
            : null;

    private static BatchPreviewItem BuildPreviewItem(
        string sourcePath,
        int sourceIndex,
        BatchProcessorPreset preset,
        string? outputFolder,
        CancellationToken cancellationToken,
        ConcurrentDictionary<string, byte>? reservedNames = null,
        string? precomputedOutputPath = null)
    {
        var info = new FileInfo(sourcePath);
        if (!info.Exists)
            throw new IOException(Strings.BatchSourceMissing);

        using var image = MagickSafeReader.Read(info.FullName);
        CodecMetadata.Restore(info.FullName, [image]);
        ToneMapForOutput(image, info.FullName, preset);
        var originalWidth = image.Width;
        var originalHeight = image.Height;
        var messages = new List<string>();
        var outputName = BuildOutputFileName(info.FullName, sourceIndex, preset);
        // No scripts are handed over, so the picture is never swapped for another here.
        var previewed = image;
        ApplyPipelineOperations(ref previewed, info.FullName, preset, messages, cancellationToken, scripts: null);

        var request = ExportRequestFromPreset(preset);
        var extension = request.Extension;
        var format = ImageExportService.TryResolveFormat(extension) ?? MagickFormat.Png;
        using var encodedImage = (MagickImage)image.Clone();
        ImageExportService.PrepareForExport(encodedImage, format, (uint)request.Quality);
        using var encoded = new MemoryStream();
        var outputWidth = encodedImage.Width;
        var outputHeight = encodedImage.Height;
        if (request.MaxBytes > 0)
        {
            var fit = ExportSizeLimit.Fit(encodedImage, (uint)request.Quality, request.MaxBytes, ImageExportService.SizeLimitEncoder(null, null, null), cancellationToken);
            if (fit is null)
            {
                messages.Add(Strings.Format(nameof(Strings.BatchCantFitUnderFormat), ExportSizeLimit.Describe(request.MaxBytes)));
            }
            else
            {
                encoded.Write(fit.Bytes);
                (outputWidth, outputHeight) = (fit.Width, fit.Height);
                messages.Add(Strings.Format(nameof(Strings.BatchQualityKeepsUnderFormat), fit.Quality, ExportSizeLimit.Describe(request.MaxBytes)));
            }
        }
        else
        {
            CodecMetadata.Write([encodedImage], encoded, encodedImage.Write);
        }

        // Reuse the run/caller's already-reserved destination when given one; otherwise resolve
        // against the shared reservation set so a preview never reports a name a sibling will take.
        // Without this, two sources whose sanitized stems collide both preview the same OutputPath.
        var outputPath = precomputedOutputPath ?? ResolveUniqueDestination(
            ResolveOutputFolder(info.FullName, outputFolder),
            Path.ChangeExtension(outputName, extension),
            reservedNames);
        var warnings = ExportCapabilityWarningService.BuildWarnings(image, info.FullName, extension, format);
        var status = BuildStatusText(preset, messages);

        return new BatchPreviewItem(
            info.FullName,
            info.Name,
            outputPath,
            extension.TrimStart('.').ToUpperInvariant(),
            FormatDimensions(originalWidth, originalHeight),
            FormatDimensions(outputWidth, outputHeight),
            FormatBytes(info.Length),
            FormatBytes(encoded.Length),
            FormatDelta(encoded.Length - info.Length),
            warnings.Count == 0 ? Strings.BatchNoFormatWarnings : string.Join(" ", warnings),
            status);
    }

    /// <summary>
    /// Reads a source picture for a run: its first frame, upright, with the metadata ImageMagick
    /// doesn't keep restored. The decode host reads watch-folder pictures with this too.
    /// </summary>
    internal static MagickImage ReadSource(string path)
    {
        var image = MagickSafeReader.Read(path);
        try
        {
            CodecMetadata.Restore(path, [image]);
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    private static MacroRunItemResult RunOne(
        string sourcePath,
        int sourceIndex,
        BatchProcessorPreset preset,
        string? outputFolder,
        bool dryRun,
        CancellationToken cancellationToken,
        ConcurrentDictionary<string, byte>? reservedNames = null,
        ScriptBatch? scripts = null,
        Func<string, MagickImage>? readSource = null)
    {
        var messages = new List<string>();
        var currentPath = sourcePath;

        try
        {
            if (!File.Exists(sourcePath))
                return new MacroRunItemResult(sourcePath, sourcePath, messages, Strings.BatchSourceMissing);

            var outputName = BuildOutputFileName(sourcePath, sourceIndex, preset);
            var request = ExportRequestFromPreset(preset);
            var outputPath = ResolveUniqueDestination(
                ResolveOutputFolder(sourcePath, outputFolder),
                Path.ChangeExtension(outputName, request.Extension),
                reservedNames);
            currentPath = outputPath;

            if (dryRun)
            {
                // Reuse the destination already reserved above so the preview reports the exact path
                // the real run would write — recomputing here would double-reserve and drift by one.
                var preview = BuildPreviewItem(sourcePath, sourceIndex, preset, outputFolder, cancellationToken, precomputedOutputPath: outputPath);
                messages.Add(Strings.FormatPlural("BatchWouldRunOperationsFormat", preset.Operations?.Count ?? 0, preset.Operations?.Count ?? 0, Path.GetFileName(sourcePath)));
                messages.Add(Strings.Format(nameof(Strings.BatchWouldWriteFormat), preview.OutputDimensions, preview.Format, preview.OutputPath));
                return new MacroRunItemResult(sourcePath, outputPath, messages, null);
            }

            // Not a using: a script step may hand back a new picture in its place.
            var image = (readSource ?? ReadSource)(sourcePath);
            try
            {
                ToneMapForOutput(image, sourcePath, preset);
                var scriptName = ApplyPipelineOperations(ref image, sourcePath, preset, messages, cancellationToken, scripts);
                if (scriptName is not null)
                {
                    // The name reserved above stays taken, which only costs a later file a number.
                    outputPath = ResolveUniqueDestination(
                        ResolveOutputFolder(sourcePath, outputFolder),
                        SanitizeFileNameStem(scriptName) + request.Extension,
                        reservedNames);
                    currentPath = outputPath;
                }

                var format = ImageExportService.TryResolveFormat(request.Extension) ?? MagickFormat.Png;
                ImageExportService.PrepareForExport(image, format, (uint)request.Quality);
                if (request.MaxBytes > 0)
                {
                    // Nothing is written when it can't fit; the error names the limit.
                    var fit = ExportSizeLimit.FitOrThrow(image, (uint)request.Quality, request.MaxBytes, ImageExportService.SizeLimitEncoder(null, null, null), cancellationToken);
                    ImageExportService.WriteAtomically(outputPath, stream => stream.Write(fit.Bytes));
                    messages.Add(Strings.Format(nameof(Strings.BatchWroteAtQualityFormat), Path.GetFileName(outputPath), fit.Quality, fit.Width, fit.Height, ExportSizeLimit.Describe(fit.Bytes.LongLength)));
                }
                else
                {
                    ImageExportService.WriteAtomically(outputPath, image);
                    messages.Add(Strings.Format(nameof(Strings.BatchWroteFormat), Path.GetFileName(outputPath)));
                }
                return new MacroRunItemResult(sourcePath, outputPath, messages, null);
            }
            finally
            {
                image.Dispose();
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.LogWarning(ex, "Batch operation chain failed for {Path}", sourcePath);
            return new MacroRunItemResult(sourcePath, currentPath, messages, ex.Message);
        }
    }

    /// <summary>
    /// An EXR, Radiance HDR or PFM picture bound for a display format gets the mapping the viewer
    /// shows it with. Written back to one of those three, it keeps its light as it is.
    /// </summary>
    private static void ToneMapForOutput(MagickImage image, string sourcePath, BatchProcessorPreset preset)
    {
        var extension = Path.GetExtension(sourcePath);
        if (ToneMapService.IsSceneLinearExtension(extension) &&
            !ToneMapService.IsSceneLinearExtension(ExportRequestFromPreset(preset).Extension))
        {
            ToneMapService.ApplyIfNeeded(image, extension, ImageLoader.HdrToneMap);
        }
    }

    internal static IReadOnlyList<MacroRunItemResult> CompactResults(IEnumerable<MacroRunItemResult?> results)
    {
        ArgumentNullException.ThrowIfNull(results);
        return results
            .Where(result => result is not null)
            .Select(result => result!)
            .ToList();
    }

    /// <summary>
    /// Runs the preset's steps on the picture in order. A script step that changes the pixels
    /// replaces <paramref name="image"/>. Returns the name a script gave the copy, if one did.
    /// </summary>
    private static string? ApplyPipelineOperations(
        ref MagickImage image,
        string sourcePath,
        BatchProcessorPreset preset,
        List<string> messages,
        CancellationToken cancellationToken,
        ScriptBatch? scripts)
    {
        string? scriptName = null;
        foreach (var operation in preset.Operations ?? [])
        {
            cancellationToken.ThrowIfCancellationRequested();
            switch (NormalizeKind(operation.Kind))
            {
                case BatchOperationKinds.Resize:
                    ApplyResize(image, operation.Parameters);
                    messages.Add(DescribeOperation(operation));
                    break;
                case BatchOperationKinds.Rotate:
                    var degrees = ParseDouble(GetParameter(operation.Parameters, "degrees", "90"), 0);
                    if (Math.Abs(degrees) > double.Epsilon)
                        image.Rotate(degrees);
                    messages.Add(DescribeOperation(operation));
                    break;
                case BatchOperationKinds.FlipHorizontal:
                    image.Flop();
                    messages.Add(DescribeOperation(operation));
                    break;
                case BatchOperationKinds.FlipVertical:
                    image.Flip();
                    messages.Add(DescribeOperation(operation));
                    break;
                case BatchOperationKinds.StripMetadata:
                    var categories = ParseCategories(GetParameter(operation.Parameters, "categories", "all"));
                    var result = MetadataEditService.StripMetadata(image, categories);
                    messages.Add(result.RemovedCount == 0
                        ? Strings.Format(nameof(Strings.BatchNoMetadataToStripFormat), MetadataEditService.CategoryLabel(categories))
                        : Strings.FormatPlural("BatchStripFieldsFormat", result.RemovedCount, result.RemovedCount, MetadataEditService.CategoryLabel(categories)));
                    break;
                case BatchOperationKinds.Script:
                    var script = GetParameter(operation.Parameters, "script", "");
                    if (scripts is null)
                        messages.Add(Strings.Format(nameof(Strings.MacroScriptWouldRunFormat), script, Path.GetFileName(sourcePath)));
                    else
                        scriptName = RunScript(ref image, sourcePath, script, scripts, messages, cancellationToken) ?? scriptName;
                    break;
                case BatchOperationKinds.RenamePattern:
                case BatchOperationKinds.ExportCopy:
                    messages.Add(DescribeOperation(operation));
                    break;
                default:
                    Log.LogDebug("Skipping unsupported batch operation {Kind} for {Path}", operation.Kind, sourcePath);
                    break;
            }
        }

        return scriptName;
    }

    private static string? RunScript(
        ref MagickImage image,
        string sourcePath,
        string script,
        ScriptBatch scripts,
        List<string> messages,
        CancellationToken cancellationToken)
    {
        ScriptRunResult run;
        // A batch keeps one host per script, and pictures here are worked on several at a time.
        lock (scripts)
            run = scripts.Run(script, sourcePath, image, cancellationToken);

        using (run)
        {
            foreach (var line in run.Log)
                messages.Add(Strings.Format(nameof(Strings.MacroScriptLogFormat), script, line));

            var fileName = Path.GetFileName(sourcePath);
            var changed = run.TakePixels();
            if (changed is not null)
            {
                image.Dispose();
                image = changed;
                messages.Add(Strings.Format(nameof(Strings.MacroScriptUpdatedFormat), script, fileName));
            }

            string? newName = null;
            if (run.NewName is { } given)
            {
                // The preset decides the format, so an extension the script kept is dropped.
                var extension = Path.GetExtension(sourcePath);
                newName = extension.Length > 0 && given.Length > extension.Length && given.EndsWith(extension, StringComparison.OrdinalIgnoreCase)
                    ? given[..^extension.Length]
                    : given;
                if (newName.Length > 200)
                    newName = newName[..200];
                messages.Add(Strings.Format(nameof(Strings.MacroScriptRenamedFormat), script, newName));
            }

            if (changed is null && newName is null && run.Log.Count == 0)
                messages.Add(Strings.Format(nameof(Strings.MacroScriptNoChangeFormat), script, fileName));
            return newName;
        }
    }

    private static void ApplyResize(MagickImage image, IReadOnlyDictionary<string, string> parameters)
    {
        var maxWidth = ParseInt(GetParameter(parameters, "maxWidth", ""), 0, int.MaxValue, 0);
        var maxHeight = ParseInt(GetParameter(parameters, "maxHeight", ""), 0, int.MaxValue, 0);
        if (maxWidth <= 0 && maxHeight <= 0)
            return;

        image.Resize(new MagickGeometry(
            maxWidth > 0 ? (uint)maxWidth : image.Width,
            maxHeight > 0 ? (uint)maxHeight : image.Height)
        {
            IgnoreAspectRatio = false,
            // "Max dimensions" is a bound, never an upscale target.
            Greater = true
        });
    }

    private static IReadOnlyList<BatchOperationStep> NormalizeOperations(
        IReadOnlyList<BatchOperationStep>? operations,
        string extension,
        int quality,
        int maxWidth,
        int maxHeight)
    {
        var normalized = new List<BatchOperationStep>();
        if (operations is not null)
        {
            foreach (var operation in operations)
            {
                if (operation is null)
                    continue;
                var step = NormalizeOperation(operation);
                if (step is not null)
                    normalized.Add(step);
            }
        }

        if (normalized.Count == 0)
        {
            if (maxWidth > 0 || maxHeight > 0)
            {
                normalized.Add(new BatchOperationStep(
                    BatchOperationKinds.Resize,
                    new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                    {
                        ["maxWidth"] = maxWidth.ToString(CultureInfo.InvariantCulture),
                        ["maxHeight"] = maxHeight.ToString(CultureInfo.InvariantCulture)
                    }));
            }

            normalized.Add(new BatchOperationStep(
                BatchOperationKinds.ExportCopy,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["extension"] = extension,
                    ["quality"] = quality.ToString(CultureInfo.InvariantCulture)
                }));
        }

        if (!normalized.Any(operation => NormalizeKind(operation.Kind) == BatchOperationKinds.ExportCopy))
        {
            normalized.Add(new BatchOperationStep(
                BatchOperationKinds.ExportCopy,
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["extension"] = extension,
                    ["quality"] = quality.ToString(CultureInfo.InvariantCulture)
                }));
        }

        return normalized;
    }

    private static BatchOperationStep? NormalizeOperation(BatchOperationStep operation)
    {
        var kind = NormalizeKind(operation.Kind);
        if (kind is not (
            BatchOperationKinds.Resize or
            BatchOperationKinds.Rotate or
            BatchOperationKinds.FlipHorizontal or
            BatchOperationKinds.FlipVertical or
            BatchOperationKinds.StripMetadata or
            BatchOperationKinds.RenamePattern or
            BatchOperationKinds.Script or
            BatchOperationKinds.ExportCopy))
        {
            return null;
        }

        var parameters = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in operation.Parameters ?? new Dictionary<string, string>())
        {
            if (!string.IsNullOrWhiteSpace(item.Key))
                parameters[item.Key.Trim()] = item.Value?.Trim() ?? "";
        }

        if (kind == BatchOperationKinds.ExportCopy)
        {
            var extension = RenameService.NormalizeExtension(GetParameter(parameters, "extension", ".png"));
            if (ImageExportService.TryResolveFormat(extension) is null)
                extension = ".png";
            parameters["extension"] = extension;
            parameters["quality"] = ParseInt(GetParameter(parameters, "quality", "92"), 1, 100, 92).ToString(CultureInfo.InvariantCulture);
            if (parameters.TryGetValue("max-bytes", out var maxBytesText))
            {
                if (long.TryParse(maxBytesText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxBytes) && maxBytes > 0)
                    parameters["max-bytes"] = maxBytes.ToString(CultureInfo.InvariantCulture);
                else
                    parameters.Remove("max-bytes");
            }
        }

        if (kind == BatchOperationKinds.Resize)
        {
            parameters["maxWidth"] = ParseInt(GetParameter(parameters, "maxWidth", "0"), 0, int.MaxValue, 0).ToString(CultureInfo.InvariantCulture);
            parameters["maxHeight"] = ParseInt(GetParameter(parameters, "maxHeight", "0"), 0, int.MaxValue, 0).ToString(CultureInfo.InvariantCulture);
        }

        if (kind == BatchOperationKinds.Rotate)
            parameters["degrees"] = ParseDouble(GetParameter(parameters, "degrees", "90"), 90).ToString(CultureInfo.InvariantCulture);

        if (kind == BatchOperationKinds.StripMetadata)
            parameters["categories"] = GetParameter(parameters, "categories", "all").Trim();

        if (kind == BatchOperationKinds.Script)
            parameters["script"] = GetParameter(parameters, "script", "").Trim();

        if (kind == BatchOperationKinds.RenamePattern)
            parameters["pattern"] = string.IsNullOrWhiteSpace(GetParameter(parameters, "pattern", "")) ? "{name}" : GetParameter(parameters, "pattern", "{name}");

        return new BatchOperationStep(kind, parameters);
    }

    private static ExportPreviewRequest ExportRequestFromPreset(BatchProcessorPreset preset)
    {
        var export = preset.Operations?
            .LastOrDefault(operation => NormalizeKind(operation.Kind) == BatchOperationKinds.ExportCopy);
        if (export is null)
            return ExportPreviewService.NormalizeRequest(new ExportPreviewRequest(preset.Extension, preset.Quality));

        return ExportPreviewService.NormalizeRequest(new ExportPreviewRequest(
            GetParameter(export.Parameters, "extension", preset.Extension),
            ParseInt(GetParameter(export.Parameters, "quality", preset.Quality.ToString(CultureInfo.InvariantCulture)), 1, 100, preset.Quality),
            MaxBytes: long.TryParse(GetParameter(export.Parameters, "max-bytes", "0"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var maxBytes) ? maxBytes : 0));
    }

    private static string BuildOutputFileName(string sourcePath, int sourceIndex, BatchProcessorPreset preset)
    {
        var stem = Path.GetFileNameWithoutExtension(sourcePath);
        foreach (var operation in preset.Operations ?? [])
        {
            if (NormalizeKind(operation.Kind) == BatchOperationKinds.RenamePattern)
                stem = ApplyPattern(GetParameter(operation.Parameters, "pattern", "{name}"), sourcePath, sourceIndex, stem);
        }

        return SanitizeFileNameStem(stem) + ExportRequestFromPreset(preset).Extension;
    }

    private static string ApplyPattern(string pattern, string path, int index, string currentStem)
        => RenamePattern.Apply(pattern, RenamePattern.ReadFacts(path) with { Name = currentStem }, index, new RenameCounter(Start: 0, Padding: 3));

    private static string SanitizeFileNameStem(string stem)
    {
        if (string.IsNullOrWhiteSpace(stem))
            return "image";

        var invalid = Path.GetInvalidFileNameChars();
        var chars = stem.Trim()
            .Select(ch => invalid.Contains(ch) ? '_' : ch)
            .ToArray();
        var sanitized = new string(chars).Trim('.', ' ');
        if (string.IsNullOrWhiteSpace(sanitized))
            return "image";
        RenameService.ThrowIfReservedDeviceName(sanitized, nameof(stem));
        return sanitized;
    }

    private static IReadOnlyList<string> NormalizeSourcePaths(IEnumerable<string> sourcePaths)
        => sourcePaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => Path.GetFullPath(path))
            .Where(File.Exists)
            .Where(SupportedImageFormats.IsSupported)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToList();

    // Only names the folder. WriteAtomically makes it just before the first real write, so a
    // preview leaves nothing behind and works beside photos in a read-only folder.
    private static string ResolveOutputFolder(string sourcePath, string? configuredOutputFolder)
        => string.IsNullOrWhiteSpace(configuredOutputFolder)
            ? Path.Combine(Path.GetDirectoryName(sourcePath) ?? Path.GetTempPath(), "Images batch output")
            : Path.GetFullPath(configuredOutputFolder);

    private static string ResolveUniqueDestination(
        string folder,
        string fileName,
        ConcurrentDictionary<string, byte>? reservedNames = null)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var attempt = 0; attempt < 10_000; attempt++)
        {
            var candidateName = attempt == 0
                ? stem + extension
                : $"{stem} ({attempt + 1}){extension}";
            var candidate = Path.Combine(folder, candidateName);
            if (!File.Exists(candidate) &&
                (reservedNames is null || reservedNames.TryAdd(candidate, 0)))
                return candidate;
        }

        var fallback = Path.Combine(folder, stem + "-" + Guid.NewGuid().ToString("N")[..8] + extension);
        reservedNames?.TryAdd(fallback, 0);
        return fallback;
    }

    private static string BuildStatusText(BatchProcessorPreset preset, IReadOnlyList<string> messages)
    {
        if (messages.Count > 0)
            return string.Join(" -> ", messages.Distinct(StringComparer.OrdinalIgnoreCase));

        var count = preset.Operations?.Count ?? 0;
        return count == 1 ? Strings.BatchOperationCountOne : Strings.Format(nameof(Strings.BatchOperationCountManyFormat), count);
    }

    public static string DescribeOperation(BatchOperationStep operation)
        => NormalizeKind(operation.Kind) switch
        {
            BatchOperationKinds.Resize => Strings.Format(nameof(Strings.BatchOpResizeSummaryFormat), GetParameter(operation.Parameters, "maxWidth", "0"), GetParameter(operation.Parameters, "maxHeight", "0")),
            BatchOperationKinds.Rotate => Strings.Format(nameof(Strings.BatchOpRotateSummaryFormat), GetParameter(operation.Parameters, "degrees", "90")),
            BatchOperationKinds.FlipHorizontal => Strings.BatchOpFlipHorizontal,
            BatchOperationKinds.FlipVertical => Strings.BatchOpFlipVertical,
            BatchOperationKinds.StripMetadata => Strings.Format(nameof(Strings.BatchOpStripSummaryFormat), GetParameter(operation.Parameters, "categories", "all")),
            BatchOperationKinds.RenamePattern => Strings.Format(nameof(Strings.BatchOpRenameSummaryFormat), GetParameter(operation.Parameters, "pattern", "{name}")),
            BatchOperationKinds.ExportCopy => long.TryParse(GetParameter(operation.Parameters, "max-bytes", "0"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var limit) && limit > 0
                ? Strings.Format(
                    nameof(Strings.BatchOpExportUnderSummaryFormat),
                    GetParameter(operation.Parameters, "extension", ".png").TrimStart('.').ToUpperInvariant(),
                    GetParameter(operation.Parameters, "quality", "92"),
                    ExportSizeLimit.Describe(limit))
                : Strings.Format(
                    nameof(Strings.BatchOpExportSummaryFormat),
                    GetParameter(operation.Parameters, "extension", ".png").TrimStart('.').ToUpperInvariant(),
                    GetParameter(operation.Parameters, "quality", "92")),
            BatchOperationKinds.Script => Strings.Format(nameof(Strings.BatchOpScriptSummaryFormat), GetParameter(operation.Parameters, "script", "")),
            _ => operation.Kind
        };

    private static MetadataStripCategory ParseCategories(string value)
    {
        var result = MetadataStripCategory.None;
        foreach (var part in value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            result |= part.ToLowerInvariant() switch
            {
                "gps" => MetadataStripCategory.Gps,
                "device" or "deviceinfo" => MetadataStripCategory.DeviceInfo,
                "timestamps" or "time" => MetadataStripCategory.Timestamps,
                "software" => MetadataStripCategory.Software,
                "all" => MetadataStripCategory.All,
                _ => MetadataStripCategory.None
            };
        }

        return result == MetadataStripCategory.None ? MetadataStripCategory.All : result;
    }

    private static string FormatDimensions(uint width, uint height)
        => width == 0 || height == 0
            ? Strings.BatchDimensionsUnknown
            : $"{width} x {height}";

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return unit == 0
            ? $"{bytes} B"
            : $"{value:0.#} {units[unit]}";
    }

    private static string FormatDelta(long bytes)
    {
        if (bytes == 0)
            return Strings.BatchSameSize;

        var sign = bytes > 0 ? "+" : "-";
        return sign + FormatBytes(Math.Abs(bytes));
    }

    private static string GetParameter(
        IReadOnlyDictionary<string, string> parameters,
        string key,
        string fallback)
        => parameters.TryGetValue(key, out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : fallback;

    private static int ParseInt(string value, int minimum, int maximum, int fallback)
        => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Clamp(parsed, minimum, maximum)
            : fallback;

    private static double ParseDouble(string value, double fallback)
        => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : fallback;

    private static string NormalizeKind(string kind)
        => (kind ?? "").Trim().ToLowerInvariant().Replace("_", "-", StringComparison.OrdinalIgnoreCase);
}
