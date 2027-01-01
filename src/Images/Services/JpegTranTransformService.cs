using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security;
using System.Security.AccessControl;
using ImageMagick;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

internal delegate JpegTranProcessResult JpegTranProcessRunner(
    string executablePath,
    IReadOnlyList<string> arguments,
    int timeoutMilliseconds);

internal sealed record JpegTranProcessResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    bool TimedOut = false,
    bool OutputLimitExceeded = false);

internal sealed record JpegTranWriteResult(
    bool Attempted,
    bool Applied,
    string Message)
{
    /// <summary>Where the transform moved the picture's points, for the photo's sidecar regions.</summary>
    public RegionMap? Regions { get; init; }
    public string? DroppedParts { get; init; }

    public static JpegTranWriteResult NotAttempted(string message) => new(false, false, message);
    public static JpegTranWriteResult AppliedResult(string message, JpegMetadataSegments.Attachments parts)
    {
        var notice = DroppedNotice(parts.HadGainMap && parts.GainMap.IsEmpty, parts.HadVideo && parts.Video.IsEmpty);
        return new(true, true, notice is null ? message : message + " " + notice) { DroppedParts = notice };
    }

    internal static string? DroppedNotice(bool gainMap, bool video) => (gainMap, video) switch
    {
        (true, true) => Strings.MainJpegGainMapAndVideoDropped,
        (true, false) => Strings.MainJpegGainMapDropped,
        (false, true) => Strings.MainJpegVideoDropped,
        _ => null
    };
    public static JpegTranWriteResult Failed(string message) => new(true, false, message);
}

internal static class JpegTranTransformService
{
    private const int TransformTimeoutMilliseconds = 30000;
    private const long JpegTranMemoryLimitBytes = 2L * 1024 * 1024 * 1024;

    // The tool wrote the file, but met something odd on the way, such as stray bytes between segments.
    private const int ExitCodeWithWarnings = 2;

    // What a rotate or crop puts beside the photo while it runs. A crash between steps leaves them behind.
    internal const string LeftoverPrefix = ".images-jpegtran-";
    private const string BackupPrefix = LeftoverPrefix + "backup-";
    private const int MaxFileNameLength = 255;

    /// <summary>A leftover younger than this may belong to a rotate still running in another window.</summary>
    internal static readonly TimeSpan LeftoverAge = TimeSpan.FromHours(1);

    private static readonly ILogger Log = Images.Services.Log.Get(nameof(JpegTranTransformService));

    private static readonly HashSet<string> JpegExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jpe", ".jfif", ".jif"
    };

    private static bool WroteFile(JpegTranProcessResult result, string outputPath)
        => result.ExitCode == 0 || (result.ExitCode == ExitCodeWithWarnings && File.Exists(outputPath));

    public static JpegTranWriteResult TryApplyExactCrop(
        string sourcePath,
        PixelSelection requestedSelection,
        int imageWidth,
        int imageHeight,
        JpegTranRuntimeStatus runtime,
        JpegTranProcessRunner? processRunner = null,
        bool allowTrim = false,
        CancellationToken cancellationToken = default)
    {
        var normalizedSourcePath = Path.GetFullPath(sourcePath);
        if (!JpegExtensions.Contains(Path.GetExtension(normalizedSourcePath)))
            return JpegTranWriteResult.NotAttempted(Strings.JpegTranCropJpegOnly);

        if (!runtime.Available || string.IsNullOrWhiteSpace(runtime.ExecutablePath))
            return JpegTranWriteResult.NotAttempted(runtime.StatusText);

        var plan = LosslessJpegTransformPolicy.PlanCrop(
            requestedSelection,
            imageWidth,
            imageHeight,
            JpegMetadataSegments.ReadMcuSize(normalizedSourcePath));
        if (!plan.CanApplyLosslessly || plan.AlignedSelection is not { } crop)
            return JpegTranWriteResult.NotAttempted(plan.UserMessage);

        if (plan.RequiresTrimConfirmation && !allowTrim)
            return JpegTranWriteResult.NotAttempted(plan.UserMessage);

        var directory = Path.GetDirectoryName(normalizedSourcePath);
        if (string.IsNullOrWhiteSpace(directory))
            return JpegTranWriteResult.Failed(Strings.Format(nameof(Strings.JpegTranCropFailedFormat), Strings.JpegTranNoDirectory));

        Directory.CreateDirectory(directory);
        var runId = NewRunId();
        var outputPath = Path.Combine(directory, OutputName(runId));
        var backupPath = Path.Combine(directory, BackupName(normalizedSourcePath, runId));
        var applied = false;

        try
        {
            using var work = WorkCopy.Of(normalizedSourcePath);
            var parts = JpegMetadataSegments.SplitForTransform(work.Input);
            var arguments = BuildCropArguments(crop, work.Output, work.Input);
            var runner = processRunner ?? RunProcess;
            var result = runner(runtime.ExecutablePath, arguments, TransformTimeoutMilliseconds);
            if (result.TimedOut)
                return JpegTranWriteResult.Failed(Strings.Format(nameof(Strings.JpegTranCropFailedFormat), Strings.JpegTranTimedOut));

            if (result.OutputLimitExceeded)
                return JpegTranWriteResult.Failed(Strings.Format(nameof(Strings.JpegTranCropFailedFormat), Strings.JpegTranOutputLimit));

            if (!WroteFile(result, work.Output))
            {
                var details = FirstNonEmptyLine(result.StandardError, result.StandardOutput);
                return JpegTranWriteResult.Failed(
                    string.IsNullOrWhiteSpace(details)
                        ? Strings.Format(nameof(Strings.JpegTranCropFailedFormat), Strings.Format(nameof(Strings.JpegTranExitCodeFormat), result.ExitCode))
                        : Strings.Format(nameof(Strings.JpegTranCropFailedFormat), Strings.Format(nameof(Strings.JpegTranExitCodeDetailsFormat), result.ExitCode, details)));
            }

            var regions = RegionMap.Start(imageWidth, imageHeight);
            regions.Crop(crop.X, crop.Y, crop.Width, crop.Height);
            cancellationToken.ThrowIfCancellationRequested();
            parts = TransformGainMap(parts, work, runtime.ExecutablePath, runner, imageWidth, imageHeight, crop, null);
            if (!FinishJpegOutput(work.Output, crop.Width, crop.Height, turnedUpright: false, regions, out var validationError, parts))
                return JpegTranWriteResult.Failed(Strings.Format(nameof(Strings.JpegTranCropFailedFormat), validationError));

            cancellationToken.ThrowIfCancellationRequested();
            File.Copy(work.Output, outputPath);
            ReplaceAtomically(outputPath, normalizedSourcePath, backupPath);
            applied = true;
            return JpegTranWriteResult.AppliedResult(
                plan.RequiresTrimConfirmation
                    ? Strings.JpegTranCropAppliedAfterTrim
                    : Strings.JpegTranCropApplied, parts) with { Regions = regions };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException or NotSupportedException)
        {
            return JpegTranWriteResult.Failed(Strings.Format(nameof(Strings.JpegTranCropFailedFormat), ex.Message));
        }
        finally
        {
            FinishRun(outputPath, backupPath, normalizedSourcePath, applied);
        }
    }

    internal static IReadOnlyList<string> BuildCropArguments(
        PixelSelection crop,
        string outputPath,
        string sourcePath)
        =>
        [
            "-copy",
            "all",
            // The plan already sits on whole blocks. A crop that touches the right or bottom edge keeps
            // the partial blocks there, so nothing is trimmed and anything else is an error.
            "-perfect",
            "-crop",
            FormattableString.Invariant($"{crop.Width}x{crop.Height}+{crop.X}+{crop.Y}"),
            "-outfile",
            outputPath,
            sourcePath
        ];

    public static JpegTranWriteResult TryApplyExactRotation(
        string sourcePath,
        LosslessJpegRotation rotation,
        int imageWidth,
        int imageHeight,
        JpegTranRuntimeStatus runtime,
        JpegTranProcessRunner? processRunner = null,
        bool allowTrim = false,
        CancellationToken cancellationToken = default)
    {
        var normalizedSourcePath = Path.GetFullPath(sourcePath);
        if (!JpegExtensions.Contains(Path.GetExtension(normalizedSourcePath)))
            return JpegTranWriteResult.NotAttempted(Strings.JpegTranRotationJpegOnly);

        if (!runtime.Available || string.IsNullOrWhiteSpace(runtime.ExecutablePath))
            return JpegTranWriteResult.NotAttempted(runtime.StatusText);

        var plan = LosslessJpegTransformPolicy.PlanRotation(
            imageWidth,
            imageHeight,
            rotation,
            JpegMetadataSegments.ReadMcuSize(normalizedSourcePath));
        if (!plan.CanApplyLosslessly || plan.PreservedSourceBounds is not { } preservedSourceBounds)
            return JpegTranWriteResult.NotAttempted(plan.UserMessage);

        if (plan.RequiresTrimConfirmation && !allowTrim)
            return JpegTranWriteResult.NotAttempted(plan.UserMessage);

        var directory = Path.GetDirectoryName(normalizedSourcePath);
        if (string.IsNullOrWhiteSpace(directory))
            return JpegTranWriteResult.Failed(Strings.Format(nameof(Strings.JpegTranRotationFailedFormat), Strings.JpegTranNoDirectory));

        Directory.CreateDirectory(directory);
        var runId = NewRunId();
        var outputPath = Path.Combine(directory, OutputName(runId));
        var backupPath = Path.Combine(directory, BackupName(normalizedSourcePath, runId));
        var applied = false;
        var expectedSize = ExpectedRotatedSize(preservedSourceBounds.Width, preservedSourceBounds.Height, rotation);

        try
        {
            using var work = WorkCopy.Of(normalizedSourcePath);
            var parts = JpegMetadataSegments.SplitForTransform(work.Input);
            var arguments = BuildRotateArguments(
                rotation,
                work.Output,
                work.Input,
                trimIncompleteEdgeBlocks: plan.RequiresTrimConfirmation);
            var runner = processRunner ?? RunProcess;
            var result = runner(runtime.ExecutablePath, arguments, TransformTimeoutMilliseconds);
            if (result.TimedOut)
                return JpegTranWriteResult.Failed(Strings.Format(nameof(Strings.JpegTranRotationFailedFormat), Strings.JpegTranTimedOut));

            if (result.OutputLimitExceeded)
                return JpegTranWriteResult.Failed(Strings.Format(nameof(Strings.JpegTranRotationFailedFormat), Strings.JpegTranOutputLimit));

            if (!WroteFile(result, work.Output))
            {
                var details = FirstNonEmptyLine(result.StandardError, result.StandardOutput);
                return JpegTranWriteResult.Failed(
                    string.IsNullOrWhiteSpace(details)
                        ? Strings.Format(nameof(Strings.JpegTranRotationFailedFormat), Strings.Format(nameof(Strings.JpegTranExitCodeFormat), result.ExitCode))
                        : Strings.Format(nameof(Strings.JpegTranRotationFailedFormat), Strings.Format(nameof(Strings.JpegTranExitCodeDetailsFormat), result.ExitCode, details)));
            }

            // A trim drops the partial blocks at the source's right and bottom edges first.
            var regions = RegionMap.Start(imageWidth, imageHeight);
            regions.Crop(preservedSourceBounds.X, preservedSourceBounds.Y, preservedSourceBounds.Width, preservedSourceBounds.Height);
            regions.Rotate((int)rotation, expectedSize.Width, expectedSize.Height);
            cancellationToken.ThrowIfCancellationRequested();
            parts = TransformGainMap(parts, work, runtime.ExecutablePath, runner, imageWidth, imageHeight, preservedSourceBounds, rotation);
            if (!FinishJpegOutput(work.Output, expectedSize.Width, expectedSize.Height, turnedUpright: true, regions, out var validationError, parts))
                return JpegTranWriteResult.Failed(Strings.Format(nameof(Strings.JpegTranRotationFailedFormat), validationError));

            cancellationToken.ThrowIfCancellationRequested();
            File.Copy(work.Output, outputPath);
            ReplaceAtomically(outputPath, normalizedSourcePath, backupPath);
            applied = true;
            return JpegTranWriteResult.AppliedResult(
                plan.RequiresTrimConfirmation
                    ? Strings.JpegTranRotationAppliedAfterTrim
                    : Strings.JpegTranRotationApplied, parts) with { Regions = regions };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException or NotSupportedException)
        {
            return JpegTranWriteResult.Failed(Strings.Format(nameof(Strings.JpegTranRotationFailedFormat), ex.Message));
        }
        finally
        {
            FinishRun(outputPath, backupPath, normalizedSourcePath, applied);
        }
    }

    // The map must cover exactly the same source area, including any confirmed edge trim.
    // A rounded crop or an independent trim would apply gain to the wrong pixels.
    private static JpegMetadataSegments.Attachments TransformGainMap(JpegMetadataSegments.Attachments parts,
        WorkCopy work, string executable, JpegTranProcessRunner runner, int imageWidth, int imageHeight,
        PixelSelection bounds, LosslessJpegRotation? rotation)
    {
        if (parts.GainMap.IsEmpty)
            return parts;

        var withoutMap = parts with { GainMap = default };
        try
        {
            var input = work.Input + ".gain.jpg";
            var output = work.Output + ".gain.jpg";
            File.WriteAllBytes(input, parts.GainMap.Span);
            using var header = MagickSafeReader.Ping(input);
            var width = (int)header.Width;
            var height = (int)header.Height;
            var mcu = JpegMetadataSegments.ReadMcuSize(input);
            int Scale(int value, int to, int from) => (long)value * to % from == 0 ? (int)((long)value * to / from) : -1;
            var area = new PixelSelection(Scale(bounds.X, width, imageWidth), Scale(bounds.Y, height, imageHeight),
                Scale(bounds.Width, width, imageWidth), Scale(bounds.Height, height, imageHeight));
            if (area.X < 0 || area.Y < 0 || area.Width <= 0 || area.Height <= 0)
                return withoutMap;

            var regions = RegionMap.Start(width, height);
            regions.Crop(area.X, area.Y, area.Width, area.Height);
            var expected = (area.Width, area.Height);
            IReadOnlyList<string> arguments;
            if (rotation is { } turn)
            {
                var plan = LosslessJpegTransformPolicy.PlanRotation(width, height, turn, mcu);
                if (plan.PreservedSourceBounds != area)
                    return withoutMap;
                expected = ExpectedRotatedSize(area.Width, area.Height, turn);
                regions.Rotate((int)turn, expected.Width, expected.Height);
                arguments = BuildRotateArguments(turn, output, input, plan.RequiresTrimConfirmation);
            }
            else
            {
                if (!LosslessJpegTransformPolicy.PlanCrop(area, width, height, mcu).IsExact)
                    return withoutMap;
                arguments = BuildCropArguments(area, output, input);
            }

            var result = runner(executable, arguments, TransformTimeoutMilliseconds);
            if (result.TimedOut || result.OutputLimitExceeded || !WroteFile(result, output) ||
                !FinishJpegOutput(output, expected.Width, expected.Height, rotation.HasValue, regions, out _, isGainMap: true))
                return withoutMap;
            return parts with { GainMap = File.ReadAllBytes(output) };
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException or MagickException)
        {
            Log.LogWarning(ex, "The JPEG gain map could not be transformed");
            return withoutMap;
        }
    }

    internal static IReadOnlyList<string> BuildRotateArguments(
        LosslessJpegRotation rotation,
        string outputPath,
        string sourcePath,
        bool trimIncompleteEdgeBlocks = false)
    {
        return
        [
            "-copy",
            "all",
            trimIncompleteEdgeBlocks ? "-trim" : "-perfect",
            "-rotate",
            ((int)rotation).ToString(CultureInfo.InvariantCulture),
            "-outfile",
            outputPath,
            sourcePath
        ];
    }

    // A version 7 GUID carries the time it was made. A backup is the photo itself under a new name,
    // so its file dates are the photo's and say nothing about when the rotate ran.
    // One run's output and backup share the id, so the tidy can tell a replace that was cut short
    // (its output is still there) from one that finished before the photo was removed.
    internal static string NewRunId() => Guid.CreateVersion7().ToString("N");

    internal static string OutputName() => OutputName(NewRunId());

    internal static string OutputName(string runId) => $"{LeftoverPrefix}{runId}.jpg";

    internal static string BackupName(string photoPath) => BackupName(photoPath, NewRunId());

    /// <summary>The photo's name rides along, so a backup left without its photo can be put back.</summary>
    internal static string BackupName(string photoPath, string runId)
    {
        var named = $"{BackupPrefix}{runId}-{Path.GetFileName(photoPath)}";
        return named.Length <= MaxFileNameLength ? named : $"{BackupPrefix}{runId}{Path.GetExtension(photoPath)}";
    }

    /// <summary>
    /// Tidies what an interrupted rotate or crop left in <paramref name="folder"/>, and records each
    /// change in the Recovery Center. A backup whose photo is gone goes back under the photo's name
    /// when its run's output is still there (the replace was cut short); without that output the
    /// photo was removed after the edit, so the Recovery Center offers the backup instead. Any
    /// other leftover is deleted. A backup that doesn't say which photo it holds may be the only
    /// copy, so it stays and the Recovery Center offers it, once, to put back under a name the user
    /// picks or to discard. Returns how many files were tidied.
    /// </summary>
    internal static int CleanLeftovers(string folder, RecoveryCenterService recoveryCenter, DateTimeOffset now)
    {
        string[] leftovers;
        try
        {
            leftovers = Directory.GetFiles(folder, LeftoverPrefix + "*");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            return 0;
        }

        // Taken before anything is deleted below. A file that only starts like Images' names isn't its own.
        leftovers = leftovers.Where(path => IsOwnLeftover(Path.GetFileName(path))).ToArray();
        var names = leftovers.Select(Path.GetFileName).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var tidied = 0;
        foreach (var path in leftovers)
        {
            try
            {
                if (now - MadeAt(path) < LeftoverAge)
                    continue;

                var name = Path.GetFileName(path);
                if (name.StartsWith(BackupPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    if (PhotoNameOf(name) is not { } photoName)
                    {
                        recoveryCenter.RecordLeftoverBackup(
                            path,
                            Path.Combine(folder, SuggestedName(path)),
                            Strings.RecoveryCenterLeftoverBackupTitle,
                            Strings.Format(nameof(Strings.RecoveryCenterLeftoverBackupDetailFormat), name));
                        continue;
                    }

                    var photo = Path.Combine(folder, photoName);
                    var cutShort = names.Contains(OutputName(name.Substring(BackupPrefix.Length, 32)));
                    if (File.Exists(photo) && cutShort)
                    {
                        // The replace stopped with the original under the backup's name, and another
                        // file has taken the photo's name since, so the backup may be the only original.
                        recoveryCenter.RecordLeftoverBackup(
                            path,
                            Path.Combine(folder, SuggestedName(path)),
                            Strings.RecoveryCenterLeftoverBackupTitle,
                            Strings.Format(nameof(Strings.RecoveryCenterLeftoverBackupNameTakenFormat), photoName, name));
                        continue;
                    }

                    if (!File.Exists(photo))
                    {
                        if (!cutShort)
                        {
                            // The replace finished and the photo was removed after it, so putting
                            // the old copy back on its own would undo that. The list offers it instead.
                            recoveryCenter.RecordLeftoverBackup(
                                path,
                                photo,
                                Strings.RecoveryCenterLeftoverBackupTitle,
                                Strings.Format(nameof(Strings.RecoveryCenterLeftoverBackupPhotoGoneFormat), photoName, name));
                            continue;
                        }

                        File.Move(path, photo);
                        recoveryCenter.RecordRename(
                            path,
                            photo,
                            Strings.JpegTranLeftoverTitle,
                            Strings.Format(nameof(Strings.JpegTranLeftoverRestoredFormat), photoName));
                        tidied++;
                        continue;
                    }
                }

                File.Delete(path);
                recoveryCenter.RecordWriteback(
                    path,
                    Strings.JpegTranLeftoverTitle,
                    Strings.Format(nameof(Strings.JpegTranLeftoverRemovedFormat), name));
                tidied++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
            {
                Log.LogWarning(ex, "Could not tidy the rotate or crop leftover {Path}", path);
            }
        }

        return tidied;
    }

    // What a run writes: an output named for its id, and a backup named for its id and then the photo's
    // name or extension. Older versions named both the same way with a random id.
    private static bool IsOwnLeftover(string name)
    {
        if (name.StartsWith(BackupPrefix, StringComparison.OrdinalIgnoreCase))
        {
            var end = BackupPrefix.Length + 32;
            return name.Length >= end &&
                Guid.TryParseExact(name.AsSpan(BackupPrefix.Length, 32), "N", out _) &&
                (name.Length == end || name[end] is '-' or '.');
        }

        return name.Length == LeftoverPrefix.Length + 32 + ".jpg".Length &&
            Guid.TryParseExact(name.AsSpan(LeftoverPrefix.Length, 32), "N", out _) &&
            name.EndsWith(".jpg", StringComparison.OrdinalIgnoreCase);
    }

    private static DateTimeOffset MadeAt(string path)
    {
        var name = Path.GetFileName(path);
        var prefix = name.StartsWith(BackupPrefix, StringComparison.OrdinalIgnoreCase) ? BackupPrefix : LeftoverPrefix;
        if (name.Length >= prefix.Length + 32 &&
            Guid.TryParseExact(name.AsSpan(prefix.Length, 32), "N", out var id) &&
            id.Version == 7)
        {
            // The first 48 bits are the milliseconds since 1970.
            var hex = id.ToString("N");
            return DateTimeOffset.FromUnixTimeMilliseconds(long.Parse(hex.AsSpan(0, 12), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        }

        // Made before names carried a time: the later of its dates is the best guess.
        var created = File.GetCreationTimeUtc(path);
        var written = File.GetLastWriteTimeUtc(path);
        return new DateTimeOffset(created > written ? created : written, TimeSpan.Zero);
    }

    // Named after when the photo was last saved, or when the rotate ran.
    private static string SuggestedName(string backupPath)
        => Strings.Format(
            nameof(Strings.RecoveryCenterLeftoverBackupNameFormat),
            MadeAt(backupPath).ToLocalTime().ToString("yyyy-MM-dd HH.mm", CultureInfo.InvariantCulture)) + Path.GetExtension(backupPath);

    private static string? PhotoNameOf(string backupName)
    {
        var start = BackupPrefix.Length + 32;
        return backupName.Length > start + 1 && backupName[start] == '-' ? backupName[(start + 1)..] : null;
    }

    internal static JpegTranProcessResult RunProcess(
        string executablePath,
        IReadOnlyList<string> arguments,
        int timeoutMilliseconds)
    {
        var psi = new ProcessStartInfo
        {
            FileName = executablePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        foreach (var argument in arguments)
            psi.ArgumentList.Add(argument);

        // Offline in an AppContainer of its own (V140-355) and in a job: one process, a memory cap,
        // and gone if Images exits. It reads its own folder and the work copy's (WorkCopy), nothing else.
        try
        {
            using var job = ChildProcessJob.Create(JpegTranMemoryLimitBytes, OfflineSandbox.JpegTran);
            var programFolder = Path.GetDirectoryName(executablePath)!;
            OfflineSandbox.JpegTran.Allow(programFolder, FileSystemRights.ReadAndExecute);
            psi.WorkingDirectory = programFolder;
            var result = BoundedProcessRunner.Run(
                psi,
                timeoutMilliseconds,
                BoundedProcessRunner.OperationOutputLimitBytes,
                BoundedProcessRunner.OperationOutputLimitBytes,
                job: job);
            return new JpegTranProcessResult(
                result.ExitCode ?? -1,
                result.StandardOutput,
                result.StandardError,
                TimedOut: result.TimedOut,
                OutputLimitExceeded: result.OutputLimitExceeded);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            Log.LogWarning(ex, "jpegtran could not start offline");
            return new JpegTranProcessResult(-1, string.Empty, ex.Message, TimedOut: false, OutputLimitExceeded: false);
        }
    }

    /// <param name="replaceFile">File.Replace, or a test's stand-in for it.</param>
    internal static void ReplaceAtomically(string outputPath, string targetPath, string backupPath, Action<string, string, string>? replaceFile = null)
    {
        replaceFile ??= static (source, target, backup) => File.Replace(source, target, backup, ignoreMetadataErrors: true);
        var replaced = false;
        var keptDate = ModifiedDatePolicy.Capture(targetPath);
        try
        {
            if (File.Exists(targetPath))
            {
                replaceFile(outputPath, targetPath, backupPath);
                replaced = true;
            }
            else
            {
                File.Move(outputPath, targetPath);
            }

            ModifiedDatePolicy.Stamp(targetPath, keptDate);
        }
        catch
        {
            // Error 1177 throws after the original has moved to the backup name, so a replace
            // that never finished can still leave the photo's name empty.
            if (replaced && File.Exists(backupPath))
                TryRestoreBackup(backupPath, targetPath);
            else
                AtomicFileReplace.RestoreMissingTarget(backupPath, targetPath);
            throw;
        }
    }

    /// <summary>
    /// A backup a replace that didn't finish left behind may be the only original, so it stays, with
    /// the run's output beside it to tell the folder tidy the replace was cut short. Otherwise the
    /// backup goes only while the photo is at its name.
    /// </summary>
    private static void FinishRun(string outputPath, string backupPath, string targetPath, bool applied)
    {
        if (!applied && File.Exists(backupPath))
            return;

        TryDeleteFile(outputPath);
        if (File.Exists(targetPath))
            TryDeleteFile(backupPath);
    }

    /// <summary>
    /// Brings the metadata up to date, then checks the file as it will replace the original.
    /// jpegtran copies tags as they are, old thumbnail included.
    /// </summary>
    private static bool FinishJpegOutput(
        string outputPath,
        int expectedWidth,
        int expectedHeight,
        bool turnedUpright,
        RegionMap regions,
        out string error,
        JpegMetadataSegments.Attachments? attachments = null,
        bool isGainMap = false)
    {
        error = "";
        var file = new FileInfo(outputPath);
        if (!file.Exists)
        {
            error = Strings.JpegTranNoOutputFile;
            return false;
        }

        if (file.Length == 0)
        {
            error = Strings.JpegTranEmptyOutputFile;
            return false;
        }

        try
        {
            using var stream = File.OpenRead(outputPath);
            Span<byte> header = stackalloc byte[3];
            if (stream.Read(header) < 3 || header[0] != 0xFF || header[1] != 0xD8 || header[2] != 0xFF)
            {
                error = Strings.JpegTranOutputNotJpeg;
                return false;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            error = ex.Message;
            return false;
        }

        try
        {
            JpegMetadataSegments.Refresh(outputPath, expectedWidth, expectedHeight, turnedUpright, regions, attachments, isGainMap);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            error = Strings.Format(nameof(Strings.JpegTranMetadataNotUpdatedFormat), ex.Message);
            return false;
        }

        try
        {
            // Read in full to prove the file decodes, then measured as stored: that's what jpegtran cuts.
            MagickSafeReader.Read(outputPath).Dispose();
            using var image = MagickSafeReader.Ping(outputPath);
            if (image.Width != expectedWidth || image.Height != expectedHeight)
            {
                error = Strings.Format(nameof(Strings.JpegTranOutputSizeMismatchFormat), image.Width, image.Height, expectedWidth, expectedHeight);
                return false;
            }
        }
        catch (Exception ex) when (ex is MagickException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            error = Strings.Format(nameof(Strings.JpegTranOutputNotDecodedFormat), ex.Message);
            return false;
        }

        return true;
    }

    private static (int Width, int Height) ExpectedRotatedSize(
        int imageWidth,
        int imageHeight,
        LosslessJpegRotation rotation)
        => rotation is LosslessJpegRotation.Rotate90 or LosslessJpegRotation.Rotate270
            ? (imageHeight, imageWidth)
            : (imageWidth, imageHeight);

    private static string FirstNonEmptyLine(params string[] values)
        => values
            .SelectMany(value => (value ?? "").Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
            .Select(line => line.Trim())
            .FirstOrDefault(line => line.Length > 0) ?? "";

    private static void TryRestoreBackup(string backupPath, string targetPath)
    {
        try
        {
            // A move within the folder is a rename, so it can't leave half a file at the target.
            File.Move(backupPath, targetPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // If rollback fails, surface the original replace failure to the caller; the backup stays.
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // Best-effort cleanup; rollback/temp files are intentionally hidden and unique.
        }
    }

    /// <summary>
    /// jpegtran reads its arguments through the ANSI code page, so it can't open a photo in a folder
    /// named in, say, Greek or Japanese. It works on a copy with a plain name in a temporary folder,
    /// and only the finished file is copied back beside the photo, where File.Replace needs it.
    /// </summary>
    private sealed class WorkCopy : IDisposable
    {
        private readonly string _folder;

        private WorkCopy(string folder)
        {
            _folder = folder;
            Input = Path.Combine(folder, "input.jpg");
            Output = Path.Combine(folder, "output.jpg");
        }

        public string Input { get; }

        public string Output { get; }

        public static WorkCopy Of(string sourcePath)
        {
            var work = new WorkCopy(Path.Combine(Path.GetTempPath(), "Images", "jpegtran-" + Guid.NewGuid().ToString("N")));
            try
            {
                Directory.CreateDirectory(work._folder);
                // The only place jpegtran's container may read or write.
                OfflineSandbox.JpegTran.Allow(work._folder, FileSystemRights.Modify);
                File.Copy(sourcePath, work.Input);
                return work;
            }
            catch
            {
                work.Dispose();
                throw;
            }
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(_folder))
                    Directory.Delete(_folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Best-effort cleanup of a folder under %TEMP%.
            }
        }
    }
}
