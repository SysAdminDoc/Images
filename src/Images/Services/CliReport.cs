using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace Images.Services;

/// <summary>
/// V20-37: <c>--system-info</c> and <c>--codec-report</c> CLI modes. Both write a structured
/// report to stdout and exit, without ever showing a window. WPF apps default to detached
/// console handles; we attach to the parent terminal (or allocate a fresh one when launched
/// from Explorer) so the output actually lands somewhere a user can read it.
///
/// The reports lift their content from <see cref="CodecCapabilityService"/> and
/// <see cref="CodecRuntime"/> so the CLI surface and the About dialog can never disagree
/// about runtime state.
/// </summary>
public static class CliReport
{
    /// <summary>
    /// Inspects argv for a CLI report flag. Returns the matching mode or <c>null</c> if no
    /// CLI report was requested. Recognized exact tokens (case-insensitive):
    /// <c>--system-info</c>, <c>--codec-report</c>, plus <c>--help</c> / <c>-h</c> /
    /// <c>--version</c> as adjacent CLI-mode aliases.
    /// </summary>
    public static CliMode? TryResolveMode(string[] args)
    {
        if (args.Length != 1) return null;
        var token = args[0];
        if (string.Equals(token, "--system-info", StringComparison.OrdinalIgnoreCase)) return CliMode.SystemInfo;
        if (string.Equals(token, "--codec-report", StringComparison.OrdinalIgnoreCase)) return CliMode.CodecReport;
        if (string.Equals(token, "--version", StringComparison.OrdinalIgnoreCase)) return CliMode.Version;
        if (string.Equals(token, "--help", StringComparison.OrdinalIgnoreCase)) return CliMode.Help;
        if (string.Equals(token, "-h", StringComparison.OrdinalIgnoreCase)) return CliMode.Help;
        if (string.Equals(token, "/?", StringComparison.Ordinal)) return CliMode.Help;
        if (string.Equals(token, "--perf-report", StringComparison.OrdinalIgnoreCase)) return CliMode.PerfReport;
        if (string.Equals(token, "--remove-sandboxes", StringComparison.OrdinalIgnoreCase)) return CliMode.RemoveSandboxes;
        return null;
    }

    /// <summary>
    /// Runs the requested CLI report and returns the process exit code. The caller is
    /// expected to terminate immediately after this returns — no UI has been shown yet.
    /// </summary>
    public static int Run(CliMode mode)
    {
        TryAttachConsole();
        try
        {
            switch (mode)
            {
                case CliMode.SystemInfo:
                    Console.Out.Write(BuildSystemInfo());
                    return 0;
                case CliMode.CodecReport:
                    Console.Out.Write(CodecCapabilityService.BuildClipboardReport());
                    return 0;
                case CliMode.Version:
                    Console.Out.WriteLine($"Images {AppInfo.Current.DisplayVersion}");
                    return 0;
                case CliMode.Help:
                    Console.Out.Write(BuildHelpText());
                    return 0;
                case CliMode.PerfReport:
                    Console.Out.Write(PerformanceBudgetService.BuildReport());
                    return 0;
                case CliMode.RemoveSandboxes:
                    return RemoveSandboxes();
                default:
                    Console.Error.WriteLine("Unknown CLI mode.");
                    return 64;
            }
        }
        catch (Exception ex)
        {
            try { Console.Error.WriteLine($"Images CLI error: {ex.Message}"); } catch { }
            return 1;
        }
        finally
        {
            try { Console.Out.Flush(); } catch { }
            try { Console.Error.Flush(); } catch { }
        }
    }

    // V140-375: when the last update check ran, whether it worked, and how big its answer was.
    internal static void AppendUpdateCheck(StringBuilder report, UpdateCheckService.CheckAttempt? attempt)
    {
        if (attempt is null)
        {
            report.AppendLine("- Last check:        never");
            return;
        }

        report.AppendLine($"- Last check:        {attempt.CheckedUtc:yyyy-MM-dd HH:mm:ss} UTC");
        report.AppendLine(attempt.Error is null
            ? $"- Result:            worked (latest {attempt.LatestTag})"
            : $"- Result:            failed: {attempt.Error}");
        report.AppendLine(attempt.ResponseBytes is { } bytes
            ? $"- Answer size:       {bytes:N0} bytes"
            : "- Answer size:       no answer");
    }

    internal static void AppendDecoderStatus(StringBuilder report, string directory)
    {
        var complete = true;
        foreach (var file in DecodeHostPool.RequiredFiles)
        {
            var present = File.Exists(Path.Combine(directory, file));
            report.AppendLine($"- {file}: {(present ? "present" : "missing")}");
            complete &= present;
        }

        // The command runs before the main window exists. About also builds reports on its UI thread.
        var app = System.Windows.Application.Current;
        var status = !complete ? "Missing files. Reinstall or re-extract Images."
            : app is not null && app.Dispatcher.CheckAccess() && app.MainWindow is not null
                ? "Run Images --system-info to check startup."
                : DecodeHostPool.ProbeSandbox(directory);
        report.AppendLine($"- Decoder sandbox:   {status}");
    }

    /// <summary>
    /// Builds the <c>--system-info</c> report. Includes app version, build, .NET runtime, OS
    /// + architecture, decoder/runtime provenance (Magick.NET version + assembly path,
    /// SharpCompress version + assembly path, Ghostscript path/version/source/SHA-256,
    /// jpegtran path/version/source/SHA-256, each export encoder's version and pin check),
    /// and the writable storage paths Images uses at runtime so support requests can
    /// pinpoint where logs / settings / caches live.
    /// </summary>
    public static string BuildSystemInfo()
    {
        var info = AppInfo.Current;
        var provenance = CodecCapabilityService.BuildProvenance();
        var ocrStatus = OcrCapabilityService.GetStatus();
        var sb = new StringBuilder();

        sb.AppendLine($"Images {info.DisplayVersion} system information");
        sb.AppendLine();

        sb.AppendLine("Application");
        sb.AppendLine($"- Version:           {info.DisplayVersion}");
        sb.AppendLine($"- Product version:   {info.ProductVersion}");
        sb.AppendLine($"- File version:      {info.FileVersion}");
        sb.AppendLine($"- Binary path:       {info.BinaryPath}");
        sb.AppendLine($"- App directory:     {provenance.AppDirectory}");
        sb.AppendLine();

        sb.AppendLine("Environment");
        sb.AppendLine($"- .NET runtime:      {provenance.Runtime}");
        sb.AppendLine($"- Operating system:  {provenance.OperatingSystem}");
        sb.AppendLine($"- OS build:          {provenance.OsBuild ?? "unknown"}");
        sb.AppendLine($"- Process arch:      {provenance.ProcessArchitecture}");
        sb.AppendLine($"- OS arch:           {RuntimeInformation.OSArchitecture}");
        sb.AppendLine($"- Processor count:   {Environment.ProcessorCount}");
        sb.AppendLine($"- Working set:       {FormatMegabytes(Environment.WorkingSet)}");
        sb.AppendLine($"- 64-bit process:    {Environment.Is64BitProcess}");
        sb.AppendLine($"- Windows OCR:       {(ocrStatus.IsAvailable ? "available" : "not available")}");
        sb.AppendLine($"- OCR languages:     {ocrStatus.LanguageSummary}");
        sb.AppendLine();

        sb.AppendLine("Decoder runtime");
        AppendDecoderStatus(sb, AppContext.BaseDirectory);
        sb.AppendLine($"- Magick.NET:        {provenance.MagickVersion}");
        if (provenance.MagickAssemblyPath is not null)
            sb.AppendLine($"- Magick.NET path:   {provenance.MagickAssemblyPath}");
        sb.AppendLine($"- Magick policy:     {provenance.MagickPolicy.EnforcementText}");
        sb.AppendLine($"- Magick limits:     {provenance.MagickPolicy.ResourceLimitSummary}");
        sb.AppendLine($"- Magick readers:    {provenance.MagickPolicy.ReadPolicySummary}");
        sb.AppendLine($"- Magick blocked:    {provenance.MagickPolicy.BlockedWriteSummary}");
        sb.AppendLine($"- Magick delegates:  {provenance.MagickPolicy.DocumentDelegateStatus}");
        sb.AppendLine($"- SharpCompress:     {provenance.SharpCompressVersion}");
        if (provenance.SharpCompressAssemblyPath is not null)
            sb.AppendLine($"- SharpCompress path: {provenance.SharpCompressAssemblyPath}");
        sb.AppendLine($"- Ghostscript:       {(provenance.GhostscriptAvailable ? "available" : "not available")}");
        sb.AppendLine($"- Ghostscript src:   {provenance.GhostscriptDirectory ?? provenance.GhostscriptSource}");
        if (provenance.GhostscriptRejection is not null)
            sb.AppendLine($"- Ghostscript skip:  {provenance.GhostscriptRejection}");
        if (provenance.GhostscriptVersion is not null)
            sb.AppendLine($"- Ghostscript ver:   {provenance.GhostscriptVersion}");
        if (provenance.GhostscriptDllPath is not null)
            sb.AppendLine($"- Ghostscript DLL:   {provenance.GhostscriptDllPath}");
        if (provenance.GhostscriptDllSha256 is not null)
            sb.AppendLine($"- Ghostscript hash:  sha256:{provenance.GhostscriptDllSha256}");
        sb.AppendLine($"- jpegtran:          {(provenance.JpegTranAvailable ? "available" : "not available")}");
        sb.AppendLine($"- jpegtran src:      {provenance.JpegTranExecutablePath ?? provenance.JpegTranSource}");
        if (provenance.JpegTranVersion is not null)
            sb.AppendLine($"- jpegtran ver:      {provenance.JpegTranVersion}");
        if (provenance.JpegTranSha256 is not null)
            sb.AppendLine($"- jpegtran hash:     sha256:{provenance.JpegTranSha256}");
        AppendExportEncoders(sb, ExportEncoderRuntime.InspectAll(readVersions: true));
        sb.AppendLine();

        sb.AppendLine("Windows codecs");
        sb.AppendLine($"- WindowsCodecs.dll: {provenance.WindowsCodecsVersion?.ToString() ?? "unknown"}");
        foreach (var package in provenance.WindowsCodecPackages)
            sb.AppendLine($"- {package.DisplayName}: {package.Summary}");
        sb.AppendLine($"- Advisory:          {WindowsCodecInventory.AdvisoryStatus(provenance.WindowsCodecPackages, provenance.OsBuild, provenance.IsServer)}");
        sb.AppendLine();

        CodecCapabilityService.AppendDependencyProvenance(
            sb,
            CodecCapabilityService.BuildDependencyProvenanceRows(provenance, ocrStatus));
        sb.AppendLine();

        sb.AppendLine("Format coverage");
        sb.AppendLine($"- Open extensions:   {SupportedImageFormats.Extensions.Count}");
        sb.AppendLine($"- Export extensions: {ImageExportService.ExportExtensions.Length}");
        sb.AppendLine();

        sb.AppendLine("Update check");
        AppendUpdateCheck(sb, UpdateCheckService.LastAttempt);
        sb.AppendLine();

        sb.AppendLine("Local data stores");
        AppendPath(sb, "App data root", AppStorage.TryGetAppDirectory());
        foreach (var snapshot in new LocalDataStoreRegistry().GetSnapshots())
        {
            var detail = snapshot.FullPath is null
                ? null
                : $"{snapshot.FullPath} ({LocalDataStoreRegistry.FormatBytes(snapshot.SizeBytes)}, {snapshot.Definition.ClearAction})";
            AppendPath(sb, snapshot.Definition.DisplayName, detail);
        }
        sb.AppendLine();

        sb.AppendLine("More");
        sb.AppendLine("- Run `Images.exe --codec-report` for the per-format capability matrix.");
        sb.AppendLine("- Open About in the app for the same information with copy-to-clipboard.");
        return sb.ToString();
    }

    // V140-323: what uninstalling and Scoop's pre_uninstall run.
    private static int RemoveSandboxes()
    {
        var result = SandboxCleanupService.RemoveAll();
        Console.Out.WriteLine($"Removed {result.Removed.Count} sandbox profiles and {result.EntriesTakenBack} folder access entries.");
        foreach (var name in result.Failed)
            Console.Error.WriteLine($"Could not remove the sandbox profile {name}.");
        return result.Failed.Count == 0 ? 0 : 1;
    }

    public static string BuildHelpText()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Images {AppInfo.Current.DisplayVersion} — Windows image viewer");
        sb.AppendLine();
        sb.AppendLine("Usage:");
        sb.AppendLine("  Images.exe [<path>]");
        sb.AppendLine("    Open the file at <path>. With no argument, launches the empty viewer.");
        sb.AppendLine();
        sb.AppendLine("  Images.exe --peek <path>");
        sb.AppendLine("    Chromeless, topmost, maximized preview of <path>. Esc closes.");
        sb.AppendLine();
        sb.AppendLine("  Images.exe --batch <path> [<path> ...]");
        sb.AppendLine("    Open the batch window with those files. Launches started together");
        sb.AppendLine("    (one per file, as Explorer's right-click entry does) share one window.");
        sb.AppendLine();
        sb.AppendLine("  Images.exe --listen <port>  |  -l <port>");
        sb.AppendLine("    Start the viewer with a loopback TCP listener on <port>.");
        sb.AppendLine("    Send the session token as the first line, then UTF-8 file paths.");
        sb.AppendLine("    The token is shown in the listen-mode toolbar tooltip and app log.");
        sb.AppendLine("    Target tcp://127.0.0.1:<port>; one authenticated path per line.");
        sb.AppendLine("    The viewer opens or refreshes the sent image live.");
        sb.AppendLine();
        sb.AppendLine("  Images.exe --system-info");
        sb.AppendLine("    Print runtime, OS, decoder, and storage-path information to stdout.");
        sb.AppendLine();
        sb.AppendLine("  Images.exe --codec-report");
        sb.AppendLine("    Print the per-format capability matrix and supported-extension list.");
        sb.AppendLine();
        sb.AppendLine("  Images.exe --perf-report");
        sb.AppendLine("    Print the performance-budget report (launch timings and thresholds).");
        sb.AppendLine();
        sb.AppendLine("  Images.exe --remove-sandboxes");
        sb.AppendLine("    Delete the sandbox profiles Images made for this Windows user, and the folder");
        sb.AppendLine("    access it gave them. Uninstalling runs this; run it before deleting a portable copy.");
        sb.AppendLine();
        sb.AppendLine("  Images.exe --catalog-search \"<terms>\"");
        sb.AppendLine("    Print indexed assets matching every filename, metadata, or tag term.");
        sb.AppendLine("    A term starting with - leaves out what matches it: \"sky -clouds\".");
        sb.AppendLine("    taken:2019, taken:2019-06, taken:2019-06-14 or taken:2019..2021 find photos by the");
        sb.AppendLine("    day they were taken, and taken:none finds photos with no capture date.");
        sb.AppendLine();
        sb.AppendLine("  Images.exe --catalog-near <lat> <lon> <radiusKm>");
        sb.AppendLine("    Print indexed assets within the requested great-circle radius.");
        sb.AppendLine();
        sb.AppendLine("  Images.exe --catalog-root-add <folder>");
        sb.AppendLine("    Register and scan a watched library folder.");
        sb.AppendLine();
        sb.AppendLine("  Images.exe --catalog-root-remove <folder>");
        sb.AppendLine("    Remove a watched folder and its rebuildable cached rows.");
        sb.AppendLine();
        sb.AppendLine("  Images.exe --catalog-root-relink <old folder> <new folder>");
        sb.AppendLine("    Point a moved watched folder at its new location; exits 2 when its files don't match.");
        sb.AppendLine();
        sb.AppendLine("  Images.exe --catalog-root-list");
        sb.AppendLine("    List watched folders; offline roots retain their cached rows.");
        sb.AppendLine();
        sb.AppendLine("  Images.exe --catalog-rescan");
        sb.AppendLine("    Rescan all registered roots without deleting offline-root rows.");
        sb.AppendLine();
        sb.AppendLine("  Images.exe --catalog-stacks [<maxHashDistance> <maxSeconds> <maxMeters>]");
        sb.AppendLine("    Print near-duplicate catalog stacks as JSON Lines (defaults: 6, 120, 250).");
        sb.AppendLine();
        sb.AppendLine("  Images.exe --catalog-trips <homeLat> <homeLon> [<minDistanceKm> <maxGapDays>]");
        sb.AppendLine("    Print GPS/capture-time trip groups as JSON Lines (defaults: 50 km, 1 day).");
        sb.AppendLine();
        sb.AppendLine("  Images.exe --catalog-events [<maxGapHours>]");
        sb.AppendLine("    Print timeline event groups and key-photo paths as JSON Lines (default: 6 hours).");
        sb.AppendLine();
        sb.AppendLine("  Images.exe --face-detect <imagePath>");
        sb.AppendLine("    Run the approved local YuNet model and print reviewable face/landmark JSON.");
        sb.AppendLine("    Requires a verified manual model import; never modifies the image or sidecar.");
        sb.AppendLine();
        sb.AppendLine("  Images.exe --face-xmp <imagePath>");
        sb.AppendLine("    Print an MWG-rs XMP draft with unassigned detected face regions.");
        sb.AppendLine();
        sb.AppendLine("  Images.exe --face-cluster <imagePath> <imagePath> [...]");
        sb.AppendLine("    Align/embed quality-approved faces locally and print SFace clusters as JSON.");
        sb.AppendLine("    Embedding vectors remain private and are never included in command output.");
        sb.AppendLine();
        sb.AppendLine("  Images.exe --object-detect <imagePath>");
        sb.AppendLine("    Print reviewed YOLOX COCO detections and object: keyword suggestions as JSON.");
        sb.AppendLine();
        sb.AppendLine("  Images.exe --object-xmp <imagePath>");
        sb.AppendLine("    Print an XMP keyword draft; never modifies the image, sidecar, or catalog.");
        sb.AppendLine();
        sb.AppendLine("  Images.exe --orientation-suggest <imagePath>");
        sb.AppendLine("    Print a conservative local document-orientation hint as JSON.");
        sb.AppendLine("    Ambiguous results are withheld; never rotates or modifies any file.");
        sb.AppendLine();
        sb.AppendLine("  Images.exe --aesthetic-score <imagePath> [imagePath ...]");
        sb.AppendLine("    Rank a batch with the approved local NIMA model and print score distributions.");
        sb.AppendLine("    Relative culling hint only; never writes Pick/Reject labels or metadata.");
        sb.AppendLine();
        sb.AppendLine("  Images.exe --scene-classify <imagePath> [imagePath ...]");
        sb.AppendLine("    Print Places365 scene predictions and review-only smart-album keywords.");
        sb.AppendLine("    Never writes keywords, metadata, files, or smart albums.");
        sb.AppendLine();
        sb.AppendLine("  Images.exe --safety-classify <imagePath> [imagePath ...]");
        sb.AppendLine("    Explicitly export local NSFW/SFW review scores to stdout as JSON.");
        sb.AppendLine("    Default-off; never stores scores or modifies files, metadata, or labels.");
        sb.AppendLine();
        sb.AppendLine("  Images.exe --version");
        sb.AppendLine("    Print the version and exit.");
        sb.AppendLine();
        sb.AppendLine("  Images.exe --help");
        sb.AppendLine("    Print this help and exit.");
        return sb.ToString();
    }

    /// <summary>Lists each pinned export encoder with its state, version and hash check.</summary>
    internal static void AppendExportEncoders(StringBuilder sb, IEnumerable<ExportEncoderStatus> encoders)
    {
        foreach (var encoder in encoders)
        {
            var pin = encoder.Pin;
            AppendRuntimeLine(sb, pin.Name, encoder.StateText);
            if (encoder.ExecutablePath is null)
                continue;

            AppendRuntimeLine(sb, $"{pin.Name} src", encoder.ExecutablePath);
            if (encoder.HashState == ExportEncoderHashState.Matches)
                AppendRuntimeLine(sb, $"{pin.Name} ver", encoder.Version ?? "version unavailable");
            if (encoder.Sha256 is not null)
            {
                AppendRuntimeLine(sb, $"{pin.Name} hash", encoder.HashState == ExportEncoderHashState.Matches
                    ? $"sha256:{encoder.Sha256} (matches the pinned {pin.Version})"
                    : $"sha256:{encoder.Sha256} (the pinned {pin.Version} is sha256:{pin.ExecutableSha256})");
            }
        }
    }

    private static void AppendRuntimeLine(StringBuilder sb, string label, string value)
        => sb.AppendLine($"- {(label + ":").PadRight(19)}{value}");

    private static void AppendPath(StringBuilder sb, string label, string? path)
    {
        var padded = (label + ":").PadRight(30);
        sb.AppendLine($"- {padded}{path ?? "(unavailable)"}");
    }

    private static string FormatMegabytes(long bytes)
    {
        var mb = bytes / (1024.0 * 1024.0);
        return $"{mb:0.0} MiB ({bytes:N0} bytes)";
    }

    /// <summary>
    /// Best-effort console attach. Tries to inherit the parent terminal's stdout/stderr so
    /// `Images.exe --system-info` prints into the launching shell. When launched from
    /// Explorer (no parent console) the call returns false and we silently let stdout fall
    /// through to whatever WPF gave us — there's no terminal to render into anyway, so the
    /// user is expected to redirect (`> info.txt`) or pipe.
    /// </summary>
    internal static bool TryAttachConsole()
    {
        try
        {
            if (Console.IsOutputRedirected || Console.IsErrorRedirected)
            {
                var redirectedStdout = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
                var redirectedStderr = new StreamWriter(Console.OpenStandardError()) { AutoFlush = true };
                Console.SetOut(redirectedStdout);
                Console.SetError(redirectedStderr);
                return true;
            }

            if (!OperatingSystem.IsWindows()) return false;
            if (!AttachConsole(ATTACH_PARENT_PROCESS)) return false;

            // Re-bind Console.Out / Console.Error to the freshly attached console so the next
            // WriteLine call reaches the parent terminal instead of the detached default
            // streams the WPF host wired up at startup.
            var stdout = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
            var stderr = new StreamWriter(Console.OpenStandardError()) { AutoFlush = true };
            Console.SetOut(stdout);
            Console.SetError(stderr);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private const uint ATTACH_PARENT_PROCESS = 0xFFFFFFFFu;

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachConsole(uint dwProcessId);
}

public enum CliMode
{
    SystemInfo,
    CodecReport,
    Version,
    Help,
    PerfReport,
    RemoveSandboxes,
}
