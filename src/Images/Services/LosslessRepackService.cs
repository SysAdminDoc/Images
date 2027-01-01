using System.IO;
using System.Threading;
using ImageMagick;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

public enum RepackOutcome
{
    /// <summary>The smaller file replaced the original.</summary>
    Repacked,
    NotSmaller,
    Unsupported,
    ToolMissing,
    /// <summary>The re-packed file decoded differently, so the original was kept.</summary>
    PixelsChanged,
    /// <summary>Kept so the picture's metadata isn't lost.</summary>
    WouldLoseMetadata,
    Failed,
}

public sealed record RepackOptions(bool StripMetadata = false, bool ProgressiveJpeg = false);

public sealed record RepackFileResult(string Path, RepackOutcome Outcome, long BytesBefore, long BytesAfter, string? Detail = null)
{
    public long BytesSaved => Outcome == RepackOutcome.Repacked ? BytesBefore - BytesAfter : 0;
}

/// <summary>The files looked at, in order. When <see cref="Canceled"/>, the files after the last one were not touched.</summary>
public sealed record RepackBatchResult(string BatchId, IReadOnlyList<RepackFileResult> Files, bool Canceled = false)
{
    public int RepackedCount => Files.Count(file => file.Outcome == RepackOutcome.Repacked);
    public long BytesSaved => Files.Sum(file => file.BytesSaved);
}

public sealed record RepackProgress(int Completed, int Total, string FileName);

internal delegate BoundedProcessResult RepackToolRunner(string executablePath, IReadOnlyList<string> arguments, int timeoutMilliseconds);

/// <summary>
/// Re-packs PNG, JPEG, WebP and GIF files in place without changing a decoded pixel: oxipng for PNG,
/// jpegtran for JPEG, cwebp (or Magick.NET when the file has metadata cwebp would drop) for lossless
/// WebP, and Magick.NET's layer optimizer for GIF. Every re-packed copy is decoded and compared with
/// the original before it replaces it, a copy is kept first as the writeback setting says, and the
/// whole run is one Recovery Center group, so one Undo puts every file back.
/// </summary>
public sealed class LosslessRepackService
{
    internal const int ToolTimeoutMilliseconds = 120_000;

    // Rows compared at a time, so two large pictures never sit in memory as whole pixel arrays.
    private const int CompareRows = 64;

    private static readonly ILogger Log = Images.Services.Log.Get(nameof(LosslessRepackService));

    private readonly RecoveryCenterService _recoveryCenter;
    private readonly Func<string, string?> _backup;
    private readonly Func<ExportEncoderKind, ExportEncoderStatus> _inspectEncoder;
    private readonly Func<JpegTranRuntimeStatus> _inspectJpegTran;
    private readonly RepackToolRunner _runTool;

    public LosslessRepackService(RecoveryCenterService recoveryCenter, SettingsService settings)
        : this(recoveryCenter, path => WritebackGuardService.EnsureBackup(path, settings))
    {
    }

    internal LosslessRepackService(
        RecoveryCenterService recoveryCenter,
        Func<string, string?> backup,
        Func<ExportEncoderKind, ExportEncoderStatus>? inspectEncoder = null,
        Func<JpegTranRuntimeStatus>? inspectJpegTran = null,
        RepackToolRunner? runTool = null)
    {
        _recoveryCenter = recoveryCenter;
        _backup = backup;
        _inspectEncoder = inspectEncoder ?? ExportEncoderRuntime.Inspect;
        _inspectJpegTran = inspectJpegTran ?? JpegTranRuntime.Inspect;
        _runTool = runTool ?? ((exe, arguments, timeout) => ExportEncoderService.RunProcess(exe, arguments, timeout));
    }

    public RepackBatchResult Repack(
        IEnumerable<string> paths,
        RepackOptions options,
        IProgress<RepackProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var batchId = Guid.NewGuid().ToString("N");
        var files = paths.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var results = new List<RepackFileResult>(files.Count);
        for (var index = 0; index < files.Count; index++)
        {
            // A file is only replaced after its last cancellation check, so stopping never leaves one half done.
            if (cancellationToken.IsCancellationRequested)
                return new RepackBatchResult(batchId, results, Canceled: true);
            try
            {
                results.Add(RepackOne(files[index], options, batchId, cancellationToken));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return new RepackBatchResult(batchId, results, Canceled: true);
            }

            progress?.Report(new RepackProgress(index + 1, files.Count, Path.GetFileName(files[index])));
        }

        return new RepackBatchResult(batchId, results);
    }

    /// <summary>False when no file of the run kept a copy, as when keeping a copy is off in Settings.</summary>
    public bool CanUndo(string batchId) => _recoveryCenter.ListRestorableBatch(batchId).Count > 0;

    /// <summary>Puts back every file of a run whose original was kept. Returns how many came back and how many could not.</summary>
    public (int Restored, int Failed) Undo(string batchId)
    {
        var restorable = _recoveryCenter.ListRestorableBatch(batchId).Count;
        var result = _recoveryCenter.RestoreBatch(batchId);
        return (restorable - result.FailedCount, result.FailedCount);
    }

    // A u8 literal would encode \x89 as two UTF-8 bytes, so the signature is spelled out.
    private static ReadOnlySpan<byte> PngSignature => [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    internal static RepackFormat DetectFormat(ReadOnlySpan<byte> header)
    {
        if (header.StartsWith(PngSignature))
            return RepackFormat.Png;
        if (header.Length >= 3 && header[0] == 0xFF && header[1] == 0xD8 && header[2] == 0xFF)
            return RepackFormat.Jpeg;
        if (header.Length >= 12 && header.StartsWith("RIFF"u8) && header[8..12].SequenceEqual("WEBP"u8))
            return RepackFormat.WebP;
        if (header.StartsWith("GIF87a"u8) || header.StartsWith("GIF89a"u8))
            return RepackFormat.Gif;
        return RepackFormat.None;
    }

    internal static IReadOnlyList<string> BuildPngArguments(RepackOptions options, string input, string output)
        => options.StripMetadata
            ? ["-o", "4", "--strip", "safe", "--quiet", "--out", output, "--", input]
            : ["-o", "4", "--quiet", "--out", output, "--", input];

    // Stripping keeps the colour profile, as oxipng's "safe" does: without it the colours change.
    internal static IReadOnlyList<string> BuildJpegArguments(RepackOptions options, string input, string output)
    {
        List<string> arguments = ["-copy", options.StripMetadata ? "icc" : "all", "-optimize"];
        if (options.ProgressiveJpeg)
            arguments.Add("-progressive");
        arguments.AddRange(["-outfile", output, input]);
        return arguments;
    }

    // -exact keeps the colour of fully transparent pixels, which the comparison checks too.
    internal static IReadOnlyList<string> BuildWebPArguments(string input, string output)
        => ["-lossless", "-z", "9", "-exact", "-metadata", "none", "-quiet", "-o", output, "--", input];

    private RepackFileResult RepackOne(string path, RepackOptions options, string batchId, CancellationToken cancellationToken)
    {
        long before = 0;
        var work = Path.Combine(Path.GetTempPath(), "Images", "repack-" + Guid.NewGuid().ToString("N"));
        try
        {
            var identity = RecoveryFileIdentity.TryRead(path);
            if (identity is null)
                return new RepackFileResult(path, RepackOutcome.Failed, 0, 0, Strings.RepackFileMissing);
            before = identity.SizeBytes;
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReadOnly))
                return new RepackFileResult(path, RepackOutcome.Failed, before, before, Strings.RepackFileReadOnly);

            var format = DetectFormat(ReadHeader(path));
            if (format == RepackFormat.None)
                return new RepackFileResult(path, RepackOutcome.Unsupported, before, before);

            // The tools work on a copy with a plain name: jpegtran can't open a path outside the ANSI code page.
            Directory.CreateDirectory(work);
            var input = Path.Combine(work, "input" + Extension(format));
            var output = Path.Combine(work, "output" + Extension(format));
            File.Copy(path, input);

            var made = format switch
            {
                RepackFormat.Png => RunPinnedEncoder(ExportEncoderKind.Oxipng, BuildPngArguments(options, input, output), output),
                RepackFormat.Jpeg => RunJpegTran(BuildJpegArguments(options, input, output), output),
                RepackFormat.WebP => RepackWebP(options, input, output),
                RepackFormat.Gif => RepackGif(options, input, output),
                _ => Made.Fail(RepackOutcome.Unsupported),
            };
            if (made.Outcome is { } outcome)
                return new RepackFileResult(path, outcome, before, before, made.Detail);

            var after = new FileInfo(output).Length;
            if (after >= before)
                return new RepackFileResult(path, RepackOutcome.NotSmaller, before, after);

            cancellationToken.ThrowIfCancellationRequested();
            if (!SamePixels(input, output, coalesce: format == RepackFormat.Gif))
            {
                Log.LogWarning("repack: {Path} decoded differently after re-packing; the original was kept", path);
                return new RepackFileResult(path, RepackOutcome.PixelsChanged, before, after);
            }

            if (LosesMetadata(input, output, format, options.StripMetadata))
            {
                Log.LogWarning("repack: {Path} would lose its colour profile, details or extra picture data; the original was kept", path);
                return new RepackFileResult(path, RepackOutcome.WouldLoseMetadata, before, after, Strings.RepackWouldLoseMetadata);
            }

            // The original changed while the tool ran: leave it alone.
            if (RecoveryFileIdentity.TryRead(path) is not { } now || !now.Matches(identity))
                return new RepackFileResult(path, RepackOutcome.Failed, before, before, Strings.RepackFileChanged);

            cancellationToken.ThrowIfCancellationRequested();
            var backupPath = _backup(path);
            Replace(output, path);
            _recoveryCenter.RecordWriteback(
                path,
                Strings.RepackRecoveryTitle,
                Strings.Format(nameof(Strings.RepackRecoveryDetailFormat), Path.GetFileName(path), FormatBytes(before), FormatBytes(after)),
                backupPath,
                batchId);
            return new RepackFileResult(path, RepackOutcome.Repacked, before, after);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or MagickException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log.LogWarning(ex, "repack: {Path} could not be re-packed", path);
            return new RepackFileResult(path, RepackOutcome.Failed, before, before, ex.Message);
        }
        finally
        {
            try
            {
                if (Directory.Exists(work))
                    Directory.Delete(work, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.LogWarning(ex, "repack: could not remove {Folder}", work);
            }
        }
    }

    private Made RunPinnedEncoder(ExportEncoderKind kind, IReadOnlyList<string> arguments, string output)
    {
        var encoder = _inspectEncoder(kind);
        if (!encoder.Available || encoder.ExecutablePath is null)
            return Made.Fail(RepackOutcome.ToolMissing, Strings.Format(nameof(Strings.RepackToolMissingFormat), encoder.Pin.Name));

        // Held open for reading only, so the checked file is the one that runs.
        using var executable = new FileStream(encoder.ExecutablePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (!string.Equals(ExportEncoderRuntime.GetSha256(executable), encoder.Pin.ExecutableSha256, StringComparison.OrdinalIgnoreCase))
            return Made.Fail(RepackOutcome.ToolMissing, Strings.Format(nameof(Strings.RepackToolMissingFormat), encoder.Pin.Name));

        return Run(encoder.Pin.Name, encoder.ExecutablePath, arguments, output, acceptsWarnings: false);
    }

    private Made RunJpegTran(IReadOnlyList<string> arguments, string output)
    {
        var jpegtran = _inspectJpegTran();
        if (!jpegtran.Available || string.IsNullOrWhiteSpace(jpegtran.ExecutablePath))
            return Made.Fail(RepackOutcome.ToolMissing, Strings.Format(nameof(Strings.RepackToolMissingFormat), "jpegtran"));

        // jpegtran exits with 2 when it wrote the file but met stray bytes on the way.
        return Run("jpegtran", jpegtran.ExecutablePath, arguments, output, acceptsWarnings: true);
    }

    private Made Run(string name, string executable, IReadOnlyList<string> arguments, string output, bool acceptsWarnings)
    {
        var result = _runTool(executable, arguments, ToolTimeoutMilliseconds);
        var wrote = result.ExitCode == 0 || (acceptsWarnings && result.ExitCode == 2);
        if (result.Status != BoundedProcessStatus.Completed || !wrote || !File.Exists(output))
        {
            var detail = result.TimedOut
                ? Strings.Format(nameof(Strings.RepackToolTimedOutFormat), name)
                : Strings.Format(nameof(Strings.RepackToolFailedFormat), name, result.ExitCode?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "?");
            return Made.Fail(RepackOutcome.Failed, detail);
        }

        return Made.Ok;
    }

    private Made RepackWebP(RepackOptions options, string input, string output)
    {
        var chunks = ReadWebPChunks(input);
        // Only a lossless still picture can be re-packed without changing a pixel.
        if (!chunks.Contains("VP8L") || chunks.Contains("VP8 ") || chunks.Contains("ANIM"))
            return Made.Fail(RepackOutcome.Unsupported, Strings.RepackWebPNotLossless);

        var hasMetadata = chunks.Contains("ICCP") || chunks.Contains("EXIF") || chunks.Contains("XMP ");
        var cwebp = _inspectEncoder(ExportEncoderKind.Cwebp);
        if (cwebp.Available && !chunks.Contains("ICCP") && (options.StripMetadata || !hasMetadata))
            return RunPinnedEncoder(ExportEncoderKind.Cwebp, BuildWebPArguments(input, output), output);

        // cwebp can't carry metadata over from a WebP, so Magick.NET writes the same lossless settings.
        using var image = MagickSafeReader.Read(input);
        if (options.StripMetadata)
            StripKeepingColourProfile(image);
        image.Quality = 100;
        image.Settings.SetDefine(MagickFormat.WebP, "lossless", true);
        image.Settings.SetDefine(MagickFormat.WebP, "method", "6");
        image.Settings.SetDefine(MagickFormat.WebP, "exact", true);
        using (var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write))
            image.Write(stream, MagickFormat.WebP);
        return Made.Ok;
    }

    private static Made RepackGif(RepackOptions options, string input, string output)
    {
        using var frames = MagickSafeReader.ReadCollection(input);
        if (options.StripMetadata)
        {
            foreach (var frame in frames)
                StripKeepingColourProfile(frame);
        }

        if (frames.Count > 1)
        {
            MagickSafeReader.Coalesce(frames);
            var first = frames[0].Clone();
            frames.Optimize();
            // Optimize trims the first frame too, and many programs then paint its clear edges in a solid colour.
            first.GifDisposeMethod = frames[0].GifDisposeMethod;
            frames[0].Dispose();
            frames[0] = first;
            frames.OptimizeTransparency();
        }

        using (var stream = new FileStream(output, FileMode.CreateNew, FileAccess.Write))
            frames.Write(stream, MagickFormat.Gif);
        return Made.Ok;
    }

    /// <summary>
    /// True when both files decode to the same frames, sizes and pixel values. A dropped opaque alpha
    /// channel, a palette or a grey colour type that oxipng chose count as the same pixels.
    /// </summary>
    internal static bool SamePixels(string originalPath, string candidatePath, bool coalesce)
    {
        using var original = MagickSafeReader.ReadCollection(originalPath);
        using var candidate = MagickSafeReader.ReadCollection(candidatePath);
        if (original.Count != candidate.Count)
            return false;
        if (coalesce && original.Count > 1)
        {
            MagickSafeReader.Coalesce(original);
            MagickSafeReader.Coalesce(candidate);
        }

        for (var index = 0; index < original.Count; index++)
        {
            var a = original[index];
            var b = candidate[index];
            if (a.Width != b.Width || a.Height != b.Height)
                return false;
            if (coalesce && (a.AnimationDelay != b.AnimationDelay || a.AnimationIterations != b.AnimationIterations))
                return false;

            var cmyk = a.ColorSpace == ColorSpace.CMYK;
            if (cmyk != (b.ColorSpace == ColorSpace.CMYK))
                return false;
            var mapping = cmyk ? "CMYK" : "RGBA";
            using var pixelsA = a.GetPixelsUnsafe();
            using var pixelsB = b.GetPixelsUnsafe();
            for (var y = 0; y < (int)a.Height; y += CompareRows)
            {
                var rows = (uint)Math.Min(CompareRows, (int)a.Height - y);
                var rowA = pixelsA.ToShortArray(0, y, a.Width, rows, mapping);
                var rowB = pixelsB.ToShortArray(0, y, b.Width, rows, mapping);
                if (rowA is null || rowB is null || !rowA.AsSpan().SequenceEqual(rowB))
                    return false;
            }
        }

        return true;
    }

    private static void StripKeepingColourProfile(IMagickImage<float> image)
    {
        var colourProfile = image.GetProfile("icc");
        image.Strip();
        if (colourProfile is not null)
            image.SetProfile(colourProfile);
    }

    /// <summary>
    /// True when the re-packed copy is missing something the original carries: the colour profile
    /// (kept even when stripping), the EXIF and XMP details (unless stripping), or data after a JPEG's
    /// picture, such as a gain map, a second view or a motion photo's video. A JPEG this can't take
    /// apart counts as losing something, so it's left alone.
    /// </summary>
    internal static bool LosesMetadata(string originalPath, string candidatePath, RepackFormat format, bool stripping)
    {
        try
        {
            if (format == RepackFormat.Jpeg && JpegMetadataSegments.HasDataAfterPicture(File.ReadAllBytes(originalPath)))
                return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or EndOfStreamException)
        {
            return true;
        }

        using var original = MagickSafeReader.Ping(originalPath);
        using var candidate = MagickSafeReader.Ping(candidatePath);
        if (original.GetProfile("icc")?.ToByteArray() is { } colourProfile &&
            !colourProfile.AsSpan().SequenceEqual(candidate.GetProfile("icc")?.ToByteArray()) &&
            !SwappedForSrgbChunk(format, candidatePath))
        {
            return true;
        }

        return !stripping &&
            ((original.HasProfile("exif") && !candidate.HasProfile("exif")) ||
             (original.HasProfile("xmp") && !candidate.HasProfile("xmp")));
    }

    // oxipng trades a standard sRGB profile for the sRGB chunk, which says the same in a few bytes.
    private static bool SwappedForSrgbChunk(RepackFormat format, string candidatePath)
    {
        if (format != RepackFormat.Png)
            return false;

        var chunks = ReadPngChunks(candidatePath);
        return chunks.Contains("sRGB") && !chunks.Contains("iCCP");
    }

    // File.Replace keeps the original's creation time, attributes and permissions, and "Keep the
    // original modified date" keeps its date as every other in-place writer does (V140-346).
    private static void Replace(string newFile, string target)
    {
        var folder = Path.GetDirectoryName(target) ?? throw new IOException(Strings.FileNoFolder);
        var staged = Path.Combine(folder, $".images-repack-{Guid.NewGuid():N}{Path.GetExtension(target)}.tmp");
        File.Copy(newFile, staged);
        try
        {
            var kept = ModifiedDatePolicy.Capture(target);
            AtomicFileReplace.ReplaceExisting(staged, target);
            ModifiedDatePolicy.Stamp(target, kept);
        }
        finally
        {
            if (File.Exists(staged))
                File.Delete(staged);
        }
    }

    private static byte[] ReadHeader(string path)
    {
        using var stream = MagickSafeReader.OpenSharedRead(path);
        var buffer = new byte[(int)Math.Min(16, stream.Length)];
        stream.ReadExactly(buffer);
        return buffer;
    }

    /// <summary>The fourCCs of a WebP's top-level chunks, read by seeking past each payload.</summary>
    internal static HashSet<string> ReadWebPChunks(string path)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        using var stream = MagickSafeReader.OpenSharedRead(path);
        Span<byte> chunk = stackalloc byte[8];
        // RIFF header (12 bytes), then chunks of fourCC, little-endian size and an even-padded payload.
        stream.Position = 12;
        while (stream.Position + 8 <= stream.Length)
        {
            stream.ReadExactly(chunk);
            names.Add(System.Text.Encoding.ASCII.GetString(chunk[..4]));
            var size = BitConverter.ToUInt32(chunk[4..]);
            stream.Position += size + (size & 1);
        }

        return names;
    }

    /// <summary>The types of a PNG's chunks, read by seeking past each payload.</summary>
    internal static HashSet<string> ReadPngChunks(string path)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        using var stream = MagickSafeReader.OpenSharedRead(path);
        Span<byte> chunk = stackalloc byte[8];
        // The 8-byte signature, then chunks of big-endian size, type, payload and a 4-byte CRC.
        stream.Position = 8;
        while (stream.Position + 8 <= stream.Length)
        {
            stream.ReadExactly(chunk);
            names.Add(System.Text.Encoding.ASCII.GetString(chunk[4..]));
            stream.Position += System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(chunk) + 4L;
        }

        return names;
    }

    private static string Extension(RepackFormat format) => format switch
    {
        RepackFormat.Png => ".png",
        RepackFormat.Jpeg => ".jpg",
        RepackFormat.WebP => ".webp",
        RepackFormat.Gif => ".gif",
        _ => ".bin",
    };

    internal static string FormatBytes(long bytes) => ImageExportService.FormatBytes(bytes);

    private readonly record struct Made(RepackOutcome? Outcome, string? Detail)
    {
        public static Made Ok => new(null, null);
        public static Made Fail(RepackOutcome outcome, string? detail = null) => new(outcome, detail);
    }
}

internal enum RepackFormat
{
    None,
    Png,
    Jpeg,
    WebP,
    Gif,
}
