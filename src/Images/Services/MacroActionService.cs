using System.Globalization;
using System.IO;
using System.Security;
using System.Text.Json;
using System.Text.Json.Serialization;
using ImageMagick;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

public sealed record MacroActionPlan(
    string Name,
    IReadOnlyList<MacroActionStep> Actions)
{
    // Built on each read so the name follows a language picked in Settings.
    public static MacroActionPlan Default => new(
        Strings.MacroDefaultName,
        [
            new MacroActionStep(
                "export-copy",
                new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["extension"] = ".png",
                    ["quality"] = "92"
                })
        ]);
}

public sealed record MacroActionStep(
    string Kind,
    IReadOnlyDictionary<string, string> Parameters);

public sealed record MacroRunOptions(
    string? OutputFolder,
    bool DryRun);

public sealed record MacroRunItemResult(
    string SourcePath,
    string FinalPath,
    IReadOnlyList<string> Messages,
    string? Error)
{
    public bool Success => Error is null;
    public bool MotionVideoRemoved { get; init; }
}

public sealed record MacroRunResult(
    IReadOnlyList<MacroRunItemResult> Items)
{
    public int SuccessCount => Items.Count(item => item.Success);
    public int FailedCount => Items.Count - SuccessCount;

    /// <summary>Every rename the run made, oldest first, so the run can be undone in one step.</summary>
    public IReadOnlyList<RenameService.UndoEntry> Renames { get; init; } = [];

    /// <summary>Set when the run's undo copies alone are larger than the size cap.</summary>
    public string? BackupNote { get; init; }

    /// <summary>
    /// The run was stopped partway. <see cref="Items"/> and <see cref="Renames"/> hold what was done
    /// before it stopped, so it can still be listed and undone.
    /// </summary>
    public bool Canceled { get; init; }
}

public sealed record MacroUndoResult(int Restored, int Failed);

public sealed class MacroActionService
{
    public const int MaxImportedActions = 128;

    public const string ScriptKind = "script";

    private readonly SettingsService _settings;
    private readonly RecoveryCenterService _recoveryCenter;

    public MacroActionService(
        SettingsService? settings = null,
        RecoveryCenterService? recoveryCenter = null,
        ScriptActionService? scripts = null)
    {
        _settings = settings ?? SettingsService.Instance;
        _recoveryCenter = recoveryCenter ?? new RecoveryCenterService();
        Scripts = scripts ?? new ScriptActionService(_settings);
    }

    /// <summary>The C# scripts a "script" step can run.</summary>
    public ScriptActionService Scripts { get; }
    private static readonly ILogger Log = Images.Services.Log.Get(nameof(MacroActionService));
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.General)
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string Serialize(MacroActionPlan plan)
        => JsonSerializer.Serialize(ToDocument(plan), JsonOptions);

    public static MacroActionPlan Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new ArgumentException(Strings.MacroJsonEmpty, nameof(json));

        var document = JsonSerializer.Deserialize<MacroActionDocument>(json, JsonOptions)
            ?? throw new JsonException(Strings.MacroJsonNoPlan);

        var actionDocuments = document.Actions
            ?? throw new JsonException(Strings.MacroPlanNeedsActionsArray);
        if (actionDocuments.Count > MaxImportedActions)
            throw new JsonException(Strings.Format(nameof(Strings.MacroPlanActionLimitFormat), MaxImportedActions));

        var actions = actionDocuments
            .OfType<MacroActionStepDocument>()
            .Where(action => !string.IsNullOrWhiteSpace(action.Kind))
            .Select(action => new MacroActionStep(
                NormalizeKind(action.Kind),
                new Dictionary<string, string>(action.Parameters ?? [], StringComparer.OrdinalIgnoreCase)))
            .ToList();

        if (actions.Count == 0)
            throw new JsonException(Strings.MacroPlanNeedsAction);

        return new MacroActionPlan(
            string.IsNullOrWhiteSpace(document.Name) ? Strings.MacroDefaultName : document.Name.Trim(),
            actions);
    }

    public static bool TryParse(string json, out MacroActionPlan plan, out string error)
    {
        try
        {
            plan = Parse(json);
            error = "";
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or JsonException or NotSupportedException)
        {
            plan = MacroActionPlan.Default;
            error = ex.Message;
            return false;
        }
    }

    /// <param name="progress">Told how many files are done after each one.</param>
    /// <param name="cancellationToken">
    /// Stops the run between files, or between one file's actions. The result then says it was
    /// canceled and keeps what was done, renames included, instead of throwing it away.
    /// </param>
    public MacroRunResult Run(
        MacroActionPlan plan,
        IEnumerable<string> sourcePaths,
        MacroRunOptions options,
        CancellationToken cancellationToken = default,
        IProgress<int>? progress = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(sourcePaths);
        ArgumentNullException.ThrowIfNull(options);

        var paths = sourcePaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => Path.GetFullPath(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Renames go through the same transaction as a rename by hand: sidecars move with the
        // photo, a sidecar that can't follow rolls the photo back, and Recovery Center records it.
        var renames = new RenameService(_recoveryCenter);
        var renamed = new List<RenameService.UndoEntry>();
        renames.Renamed += (_, entry) => renamed.Add(entry);

        // Each script the plan uses compiles once and runs in one host for the whole batch.
        using var scripts = plan.Actions.Any(action => NormalizeKind(action.Kind) == ScriptKind) ? Scripts.OpenBatch() : null;

        using var copies = WritebackGuardService.BeginBatch();
        var results = new List<MacroRunItemResult>(paths.Count);
        var canceled = false;
        for (var index = 0; index < paths.Count && !canceled; index++)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                results.Add(RunOne(plan, paths[index], index + 1, options, renames, scripts, cancellationToken));
                progress?.Report(results.Count);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // A file stopped between its actions has no line of its own, but a rename it got
                // is in the run's renames and its Undo.
                canceled = true;
            }
        }

        return new MacroRunResult(results) { Renames = renamed, BackupNote = copies.OverCapNote, Canceled = canceled };
    }

    /// <summary>
    /// Puts back every rename a run made, newest first, so a file renamed twice ends up under its
    /// first name. Each step is recorded in Recovery Center like any other undo.
    /// </summary>
    public MacroUndoResult UndoRenames(MacroRunResult run)
    {
        ArgumentNullException.ThrowIfNull(run);

        var renames = new RenameService(_recoveryCenter);
        var restored = 0;
        var failed = 0;
        for (var i = run.Renames.Count - 1; i >= 0; i--)
        {
            try
            {
                if (renames.Revert(run.Renames[i]) is null)
                    failed++;
                else
                    restored++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
            {
                Log.LogWarning(ex, "Macro rename undo failed for {Extension}", Path.GetExtension(run.Renames[i].ToPath));
                failed++;
            }
        }

        return new MacroUndoResult(restored, failed);
    }

    private MacroRunItemResult RunOne(
        MacroActionPlan plan,
        string sourcePath,
        int index,
        MacroRunOptions options,
        RenameService renames,
        ScriptBatch? scripts,
        CancellationToken cancellationToken)
    {
        var messages = new List<string>();
        var currentPath = sourcePath;
        var motionVideoRemoved = false;

        // A copy this macro exported is new, so it needs no backup of its own.
        var isOwnExport = false;

        try
        {
            if (!File.Exists(sourcePath))
                return new MacroRunItemResult(sourcePath, sourcePath, messages, Strings.MacroSourceMissing);

            foreach (var action in plan.Actions)
            {
                cancellationToken.ThrowIfCancellationRequested();

                switch (NormalizeKind(action.Kind))
                {
                    case "strip-gps":
                        messages.Add(StripGps(currentPath, options.DryRun, isOwnExport, ref motionVideoRemoved));
                        break;
                    case "strip-metadata":
                        messages.Add(StripMetadata(currentPath, action.Parameters, options.DryRun, isOwnExport, ref motionVideoRemoved));
                        break;
                    case "export-copy":
                        currentPath = ExportCopy(currentPath, action.Parameters, options, messages);
                        isOwnExport = true;
                        break;
                    case "rename-pattern":
                        currentPath = RenamePattern(currentPath, action.Parameters, index, options.DryRun, renames, messages);
                        break;
                    case ScriptKind:
                        (currentPath, isOwnExport) = RunScript(currentPath, isOwnExport, action.Parameters, options, scripts!, renames, messages, cancellationToken);
                        break;
                    default:
                        messages.Add(Strings.Format(nameof(Strings.MacroSkippedUnknownActionFormat), action.Kind));
                        break;
                }
            }

            return new MacroRunItemResult(sourcePath, currentPath, messages, null) { MotionVideoRemoved = motionVideoRemoved };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or InvalidOperationException or NotSupportedException or MagickException)
        {
            Log.LogWarning(ex, "Macro action failed for {Path}", sourcePath);
            return new MacroRunItemResult(sourcePath, currentPath, messages, ex.Message) { MotionVideoRemoved = motionVideoRemoved };
        }
    }

    private string StripGps(string path, bool dryRun, bool isOwnExport, ref bool motionVideoRemoved)
    {
        if (!ImageExportService.CanOverwrite(path))
            return Strings.Format(nameof(Strings.MacroGpsStripSkippedFormat), Path.GetFileName(path));
        if (dryRun)
            return Strings.Format(nameof(Strings.MacroWouldStripGpsFormat), Path.GetFileName(path));

        string? backupPath = null;
        var result = MetadataEditService.StripMetadata(path, MetadataStripCategory.Gps, BackupFirst(path, isOwnExport, copy => backupPath = copy));
        motionVideoRemoved |= result.MotionVideoRemoved;
        var removed = result.RemovedCount;
        if (removed > 0 && !isOwnExport)
            _recoveryCenter.RecordWriteback(
                path,
                Images.Localization.Strings.MainGpsWriteback,
                result.Describe(Strings.FormatPlural("MacroRecoveryGpsRemovedFormat", removed, removed, Path.GetFileName(path))),
                backupPath);
        return removed == 0
            ? Strings.Format(nameof(Strings.MacroNoGpsFoundFormat), Path.GetFileName(path))
            : result.Describe(Strings.FormatPlural("MacroGpsRemovedFormat", removed, removed, Path.GetFileName(path)));
    }

    /// <summary>What runs right before the file is rewritten: a backup, unless the macro made the file itself.</summary>
    private Action? BackupFirst(string path, bool isOwnExport, Action<string?> kept)
        => isOwnExport ? null : () => kept(WritebackGuardService.EnsureBackup(path, _settings));

    private string StripMetadata(string path, IReadOnlyDictionary<string, string> parameters, bool dryRun, bool isOwnExport, ref bool motionVideoRemoved)
    {
        if (!ImageExportService.CanOverwrite(path))
            return Strings.Format(nameof(Strings.MacroMetadataStripSkippedFormat), Path.GetFileName(path));

        var categories = ParseCategories(GetParameter(parameters, "categories", "all"));
        if (categories == MetadataStripCategory.None)
            return Strings.Format(nameof(Strings.MacroNoMetadataCategoriesFormat), Path.GetFileName(path));

        var label = MetadataEditService.CategoryLabel(categories);

        if (dryRun)
        {
            var preview = MetadataEditService.PreviewStrip(path, categories);
            return preview.RemovedCount == 0
                ? Strings.Format(nameof(Strings.MacroNoMetadataToStripFormat), label, Path.GetFileName(path))
                : Strings.FormatPlural("MacroWouldStripFieldsFormat", preview.RemovedCount, preview.RemovedCount, label, Path.GetFileName(path));
        }

        string? backupPath = null;
        var result = MetadataEditService.StripMetadata(path, categories, BackupFirst(path, isOwnExport, copy => backupPath = copy));
        motionVideoRemoved |= result.MotionVideoRemoved;
        if (result.RemovedCount > 0 && !isOwnExport)
            _recoveryCenter.RecordWriteback(
                path,
                string.Format(CultureInfo.InvariantCulture, Images.Localization.Strings.MainMetadataWriteback, label),
                result.Describe(Strings.FormatPlural("MacroRecoveryFieldsRemovedFormat", result.RemovedCount, result.RemovedCount, label, Path.GetFileName(path))),
                backupPath);
        return result.RemovedCount == 0
            ? Strings.Format(nameof(Strings.MacroNoMetadataFoundFormat), label, Path.GetFileName(path))
            : result.Describe(Strings.FormatPlural("MacroFieldsRemovedFormat", result.RemovedCount, result.RemovedCount, label, Path.GetFileName(path)));
    }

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
        return result;
    }

    private static string ExportCopy(
        string path,
        IReadOnlyDictionary<string, string> parameters,
        MacroRunOptions options,
        List<string> messages)
    {
        var extension = GetParameter(parameters, "extension", ".png");
        extension = RenameService.NormalizeExtension(extension);
        if (string.IsNullOrWhiteSpace(extension))
            extension = ".png";

        var outputFolder = ResolveOutputFolder(path, options.OutputFolder);
        var targetName = Path.GetFileNameWithoutExtension(path) + extension;
        var targetPath = ResolveUniqueDestination(outputFolder, targetName);
        var format = ImageExportService.TryResolveFormat(extension) ?? MagickFormat.Png;
        if (options.DryRun)
        {
            AppendExportWarnings(path, extension, format, messages);
            messages.Add(Strings.Format(nameof(Strings.MacroWouldExportFormat), Path.GetFileName(path), targetPath));
            return targetPath;
        }

        using var image = MagickSafeReader.Read(path);
        CodecMetadata.Restore(path, [image]);
        ApplyResize(image, parameters);
        AppendExportWarnings(image, path, extension, format, messages);

        var quality = (uint)ParseInt(GetParameter(parameters, "quality", "92"), 1, 100, 92);
        ImageExportService.PrepareForExport(image, format, quality);
        ImageExportService.WriteAtomically(targetPath, image);
        messages.Add(Strings.Format(nameof(Strings.MacroExportedFormat), Path.GetFileName(targetPath)));
        return targetPath;
    }

    private static void AppendExportWarnings(
        string path,
        string extension,
        MagickFormat format,
        List<string> messages)
    {
        try
        {
            using var image = MagickSafeReader.Read(path);
            AppendExportWarnings(image, path, extension, format, messages);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or InvalidOperationException or NotSupportedException or MagickException)
        {
            messages.Add(Strings.Format(nameof(Strings.MacroExportLossCheckFailedFormat), Path.GetFileName(path)));
            Log.LogDebug(ex, "Could not inspect export warnings for {Path}", path);
        }
    }

    private static void AppendExportWarnings(
        MagickImage image,
        string path,
        string extension,
        MagickFormat format,
        List<string> messages)
    {
        foreach (var warning in ExportCapabilityWarningService.BuildWarnings(image, path, extension, format))
            messages.Add(Strings.Format(nameof(Strings.MacroWarningFormat), warning));
    }

    private static string RenamePattern(
        string path,
        IReadOnlyDictionary<string, string> parameters,
        int index,
        bool dryRun,
        RenameService renames,
        List<string> messages)
    {
        var pattern = GetParameter(parameters, "pattern", "{name}-{index}");
        var folder = Path.GetDirectoryName(path) ?? "";
        var extension = Path.GetExtension(path);
        var stem = ApplyPattern(pattern, path, index);
        var target = RenameService.ResolveTargetPath(folder, stem, extension, path);

        if (string.Equals(target, path, StringComparison.OrdinalIgnoreCase))
        {
            messages.Add(Strings.Format(nameof(Strings.MacroRenameSkippedFormat), Path.GetFileName(path)));
            return path;
        }

        if (dryRun)
        {
            messages.Add(Strings.Format(nameof(Strings.MacroWouldRenameFormat), Path.GetFileName(path), Path.GetFileName(target)));
            return target;
        }

        var result = renames.Commit(path, stem, extension);
        if (!result.Changed)
        {
            messages.Add(Strings.Format(nameof(Strings.MacroRenameSkippedFormat), Path.GetFileName(path)));
            return path;
        }

        messages.Add(Strings.Format(nameof(Strings.MacroRenamedToFormat), Path.GetFileName(result.FinalPath)));
        return result.FinalPath;
    }

    /// <summary>
    /// Runs a C# script on the picture. Changed pixels are saved as a copy in the output folder,
    /// never over the original; a copy this macro made is updated in place. A new name goes through
    /// the same undoable rename as a rename step.
    /// </summary>
    private static (string Path, bool IsOwnExport) RunScript(
        string path,
        bool isOwnExport,
        IReadOnlyDictionary<string, string> parameters,
        MacroRunOptions options,
        ScriptBatch scripts,
        RenameService renames,
        List<string> messages,
        CancellationToken cancellationToken)
    {
        var name = GetParameter(parameters, "script", "");
        if (options.DryRun)
        {
            scripts.Prepare(name, cancellationToken);
            messages.Add(Strings.Format(nameof(Strings.MacroScriptWouldRunFormat), name, Path.GetFileName(path)));
            return (path, isOwnExport);
        }

        using var run = scripts.Run(name, path, cancellationToken);
        foreach (var line in run.Log)
            messages.Add(Strings.Format(nameof(Strings.MacroScriptLogFormat), name, line));

        var changed = false;
        if (run.Pixels is { } pixels)
        {
            var target = isOwnExport ? path : ScriptCopyPath(path, parameters, options);
            var format = ImageExportService.TryResolveFormat(Path.GetExtension(target)) ?? MagickFormat.Png;
            ImageExportService.PrepareForExport(pixels, format, (uint)ParseInt(GetParameter(parameters, "quality", "92"), 1, 100, 92));
            ImageExportService.WriteAtomically(target, pixels);
            messages.Add(Strings.Format(
                isOwnExport ? nameof(Strings.MacroScriptUpdatedFormat) : nameof(Strings.MacroScriptSavedFormat),
                name,
                Path.GetFileName(target)));
            path = target;
            isOwnExport = true;
            changed = true;
        }

        if (run.NewName is { } newName)
        {
            var extension = Path.GetExtension(path);
            var stem = newName.EndsWith(extension, StringComparison.OrdinalIgnoreCase) && newName.Length > extension.Length
                ? newName[..^extension.Length]
                : newName;
            var result = renames.Commit(path, stem.Length <= 200 ? stem : stem[..200], extension);
            messages.Add(Strings.Format(
                result.Changed ? nameof(Strings.MacroScriptRenamedFormat) : nameof(Strings.MacroScriptRenameSkippedFormat),
                name,
                Path.GetFileName(result.FinalPath)));
            path = result.FinalPath;
            changed = true;
        }

        if (!changed && run.Log.Count == 0)
            messages.Add(Strings.Format(nameof(Strings.MacroScriptNoChangeFormat), name, Path.GetFileName(path)));
        return (path, isOwnExport);
    }

    private static string ScriptCopyPath(string path, IReadOnlyDictionary<string, string> parameters, MacroRunOptions options)
    {
        var extension = RenameService.NormalizeExtension(GetParameter(parameters, "extension", Path.GetExtension(path)));
        if (string.IsNullOrWhiteSpace(extension) || ImageExportService.TryResolveFormat(extension) is null)
            extension = ".png";
        extension = ImageExportService.NormalizeExportExtension(extension);
        return ResolveUniqueDestination(ResolveOutputFolder(path, options.OutputFolder), Path.GetFileNameWithoutExtension(path) + extension);
    }

    private static void ApplyResize(MagickImage image, IReadOnlyDictionary<string, string> parameters)
    {
        var maxWidth = ParseInt(GetParameter(parameters, "maxWidth", ""), 0, int.MaxValue, 0);
        var maxHeight = ParseInt(GetParameter(parameters, "maxHeight", ""), 0, int.MaxValue, 0);
        if (maxWidth <= 0 && maxHeight <= 0)
            return;

        var width = maxWidth > 0 ? (uint)maxWidth : image.Width;
        var height = maxHeight > 0 ? (uint)maxHeight : image.Height;
        image.Resize(new MagickGeometry(width, height)
        {
            IgnoreAspectRatio = false,
            // "Max dimensions" is a bound, never an upscale target.
            Greater = true
        });
    }

    private static string ApplyPattern(string pattern, string path, int index)
        => Services.RenamePattern.Apply(pattern, Services.RenamePattern.ReadFacts(path), index, new RenameCounter(Start: 0, Padding: 3));

    // Only names the folder. WriteAtomically makes it just before the first real write, so a
    // preview leaves nothing behind and works beside photos in a read-only folder.
    private static string ResolveOutputFolder(string sourcePath, string? configuredOutputFolder)
        => string.IsNullOrWhiteSpace(configuredOutputFolder)
            ? Path.Combine(Path.GetDirectoryName(sourcePath) ?? Path.GetTempPath(), "Images macro output")
            : Path.GetFullPath(configuredOutputFolder);

    private static string ResolveUniqueDestination(string folder, string fileName)
    {
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var attempt = 0; attempt < 10_000; attempt++)
        {
            var candidateName = attempt == 0
                ? stem + extension
                : $"{stem} ({attempt + 1}){extension}";
            var candidate = Path.Combine(folder, candidateName);
            if (!File.Exists(candidate))
                return candidate;
        }

        return Path.Combine(folder, stem + "-" + Guid.NewGuid().ToString("N")[..8] + extension);
    }

    private static MacroActionDocument ToDocument(MacroActionPlan plan)
        => new()
        {
            Name = plan.Name,
            Actions = plan.Actions
                .Select(action => new MacroActionStepDocument
                {
                    Kind = NormalizeKind(action.Kind),
                    Parameters = new Dictionary<string, string>(action.Parameters, StringComparer.OrdinalIgnoreCase)
                })
                .ToList()
        };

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

    private static string NormalizeKind(string kind)
        => kind.Trim().ToLowerInvariant().Replace("_", "-", StringComparison.OrdinalIgnoreCase);

    private sealed class MacroActionDocument
    {
        public string Name { get; set; } = Strings.MacroDefaultName;
        public List<MacroActionStepDocument>? Actions { get; set; } = [];
    }

    private sealed class MacroActionStepDocument
    {
        public string Kind { get; set; } = "";
        public Dictionary<string, string>? Parameters { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
