using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using ImageMagick;
using Images.Localization;

namespace Images.Services;

/// <summary>
/// Configures optional decoder/runtime components that are not part of WIC or Magick.NET itself.
/// Ghostscript may be shipped beside the app when licensing permits, or discovered from a system
/// install as a convenience for local/developer machines.
/// </summary>
public static class CodecRuntime
{
    private static readonly object Sync = new();
    private static bool _configured;
    private static CodecRuntimeStatus _status = CodecRuntimeStatus.Unconfigured;

    public static CodecRuntimeStatus Status
    {
        get
        {
            Configure();
            return _status;
        }
    }

    public static CodecRuntimeStatus Configure()
    {
        lock (Sync)
        {
            if (_configured) return _status;

            var selection = SelectGhostscript(GhostscriptCandidates());
            var ghostscriptDirectory = selection.Directory;
            var ghostscriptSource = selection.Source;
            var ghostscriptRejection = selection.Rejections.Count == 0
                ? null
                : string.Join("; ", selection.Rejections);

            if (ghostscriptDirectory is not null)
            {
                MagickNET.SetGhostscriptDirectory(ghostscriptDirectory);
            }

            var policy = MagickSecurityPolicy.Configure(
                documentDelegateAvailable: ghostscriptDirectory is not null,
                documentDelegateSource: ghostscriptSource);

            _status = new CodecRuntimeStatus(
                GhostscriptAvailable: ghostscriptDirectory is not null,
                GhostscriptDirectory: ghostscriptDirectory,
                GhostscriptSource: ghostscriptSource,
                MagickStatus: Strings.Format(nameof(Strings.CodecRuntimeMagickConfiguredFormat), GetMagickAssemblyVersion(), policy.EnforcementText),
                DocumentStatus: BuildDocumentStatus(ghostscriptDirectory, ghostscriptSource, ghostscriptRejection))
            {
                GhostscriptRejection = ghostscriptRejection,
            };

            _configured = true;
            return _status;
        }
    }

    /// <summary>
    /// Returns the assembly-informational version of Magick.NET, falling back to the file
    /// version on failure. Used by both runtime status and CLI/About reports so the version
    /// shown to users always matches what's actually loaded into the process.
    /// </summary>
    public static string GetMagickAssemblyVersion()
    {
        try
        {
            var asm = typeof(MagickNET).Assembly;
            var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info)) return info;
            return asm.GetName().Version?.ToString() ?? Strings.CodecUnknown;
        }
        catch
        {
            return Strings.CodecUnknown;
        }
    }

    /// <summary>
    /// Returns the on-disk path of the loaded Magick.NET managed assembly, when discoverable.
    /// Used in provenance reports (About + <c>--system-info</c>) so users can verify they
    /// are running an app-local copy and not something shimmed in from elsewhere.
    /// </summary>
    public static string? GetMagickAssemblyPath()
    {
        try
        {
            var loc = typeof(MagickNET).Assembly.Location;
            return string.IsNullOrEmpty(loc) ? null : loc;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Returns the path to the Ghostscript shared library actually configured for Magick.NET,
    /// or <c>null</c> when Ghostscript is not available. The path is also where the SHA-256
    /// fingerprint in <see cref="GetGhostscriptDllSha256"/> is computed from.
    /// </summary>
    public static string? GetGhostscriptDllPath()
    {
        var status = Status;
        if (status.GhostscriptDirectory is null) return null;

        var dll64 = Path.Combine(status.GhostscriptDirectory, "gsdll64.dll");
        if (File.Exists(dll64)) return dll64;
        var dll32 = Path.Combine(status.GhostscriptDirectory, "gsdll32.dll");
        if (File.Exists(dll32)) return dll32;
        return null;
    }

    /// <summary>
    /// Hex-encoded SHA-256 of the configured Ghostscript shared library, or <c>null</c> when
    /// the library is missing/unreadable. Provenance: lets the user (or release maintainer)
    /// verify the bundled DLL matches the approved redistributable that was reviewed.
    /// </summary>
    public static string? GetGhostscriptDllSha256()
    {
        var path = GetGhostscriptDllPath();
        if (path is null) return null;

        try
        {
            using var stream = File.OpenRead(path);
            var hash = SHA256.HashData(stream);
            return Convert.ToHexStringLower(hash);
        }
        catch
        {
            return null;
        }
    }

    private static string BuildDocumentStatus(string? directory, string source, string? rejection)
    {
        if (directory is not null)
        {
            var enabled = Strings.Format(nameof(Strings.CodecRuntimePreviewsEnabledFormat), source);
            return rejection is null ? enabled : $"{enabled}; {rejection}";
        }

        return rejection is null
            ? Strings.CodecRuntimeGhostscriptNeeded
            : Strings.Format(nameof(Strings.CodecRuntimeGhostscriptVersionNeededFormat),
                NativeRuntimeVersionService.MinimumGhostscriptVersion,
                rejection);
    }

    /// <summary>
    /// Walks the candidates in order and takes the first copy at or above
    /// <see cref="NativeRuntimeVersionService.MinimumGhostscriptVersion"/>. A copy that is older, or
    /// whose version can't be read, is skipped with a reason and the search goes on, so an old
    /// override never displaces a good bundled copy.
    /// </summary>
    internal static GhostscriptSelection SelectGhostscript(
        IEnumerable<(string Path, string Source)> candidates,
        Func<string, Version?>? readVersion = null)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        readVersion ??= ReadGhostscriptVersion;

        var rejections = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates)
        {
            var resolved = ResolveGhostscriptDirectory(candidate.Path);
            if (resolved is null || !seen.Add(Path.GetFullPath(resolved))) continue;

            var version = readVersion(resolved);
            if (NativeRuntimeVersionService.IsGhostscriptVersionSupported(version))
                return new GhostscriptSelection(resolved, candidate.Source, version, rejections);

            rejections.Add(version is null
                ? Strings.Format(nameof(Strings.CodecRuntimeGhostscriptUnreadableFormat), candidate.Source, resolved)
                : Strings.Format(nameof(Strings.CodecRuntimeGhostscriptOutdatedFormat),
                    candidate.Source,
                    NativeRuntimeVersionService.FormatGhostscriptVersion(version),
                    resolved,
                    NativeRuntimeVersionService.MinimumGhostscriptVersion));
        }

        return new GhostscriptSelection(null, Strings.CodecRuntimeNotFound, null, rejections);
    }

    /// <summary>
    /// Reads the version from the library's own version resource. A library without one falls
    /// back to the "gs10.08.1" folder Artifex installs into.
    /// </summary>
    internal static Version? ReadGhostscriptVersion(string directory)
    {
        foreach (var name in new[] { "gsdll64.dll", "gsdll32.dll" })
        {
            var library = Path.Combine(directory, name);
            if (!File.Exists(library)) continue;

            try
            {
                var info = FileVersionInfo.GetVersionInfo(library);
                if (info.FileMajorPart > 0)
                    return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Unreadable resource: the folder name below is the only evidence left.
            }
        }

        return TryReadVersionFromFolderName(directory, out var fromFolder) ? fromFolder : null;
    }

    private static bool TryReadVersionFromFolderName(string directory, out Version version)
    {
        var trimmed = Path.TrimEndingDirectorySeparator(directory);
        if (NativeRuntimeVersionService.TryParseGhostscriptVersion(Path.GetFileName(trimmed), out version))
            return true;

        var parent = Path.GetDirectoryName(trimmed);
        return NativeRuntimeVersionService.TryParseGhostscriptVersion(Path.GetFileName(parent), out version);
    }

    private const string GhostscriptOverrideVariable = "IMAGES_GHOSTSCRIPT_DIR";

    /// <summary>
    /// V140-324: the folder <c>IMAGES_GHOSTSCRIPT_DIR</c> names, when the copy there is the one in
    /// use, so the decoder's container can be let in. A copy in Images' own folder or in Program
    /// Files is already readable to it, so this is null for those.
    /// </summary>
    internal static string? GhostscriptFolderToOpen(CodecRuntimeStatus status, string? overrideFolder)
        => status.GhostscriptAvailable &&
           status.GhostscriptSource == GhostscriptOverrideVariable &&
           !string.IsNullOrWhiteSpace(overrideFolder) &&
           Directory.Exists(overrideFolder)
            ? Path.GetFullPath(overrideFolder)
            : null;

    internal static string? GhostscriptFolderToOpen()
        => GhostscriptFolderToOpen(Status, Environment.GetEnvironmentVariable(GhostscriptOverrideVariable));

    private static IEnumerable<(string Path, string Source)> GhostscriptCandidates()
    {
        var baseDir = AppContext.BaseDirectory;

        var env = Environment.GetEnvironmentVariable(GhostscriptOverrideVariable);
        if (!string.IsNullOrWhiteSpace(env))
            yield return (env, GhostscriptOverrideVariable);

        yield return (Path.Combine(baseDir, "codecs", "ghostscript"), Strings.CodecRuntimeBundledGhostscript);
        yield return (Path.Combine(baseDir, "Codecs", "Ghostscript"), Strings.CodecRuntimeBundledGhostscript);
        yield return (Path.Combine(baseDir, "ghostscript"), Strings.CodecRuntimeBundledGhostscript);
        yield return (Path.Combine(baseDir, "gs"), Strings.CodecRuntimeBundledGhostscript);

        var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        foreach (var dir in EnumerateGhostscriptInstalls(programFiles))
            yield return (dir, Strings.CodecRuntimeInstalledGhostscript);

        var programFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        foreach (var dir in EnumerateGhostscriptInstalls(programFilesX86))
            yield return (dir, Strings.CodecRuntimeInstalledGhostscript);
    }

    internal static IEnumerable<string> EnumerateGhostscriptInstalls(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) yield break;

        var gsRoot = Path.Combine(root, "gs");
        if (!Directory.Exists(gsRoot)) yield break;

        IEnumerable<string> dirs;
        try
        {
            // Newest first by number. Sorting the names as text would put gs9.56.1 ahead of gs10.08.1.
            dirs = Directory.EnumerateDirectories(gsRoot, "gs*", SearchOption.TopDirectoryOnly)
                .OrderByDescending(dir =>
                    NativeRuntimeVersionService.TryParseGhostscriptVersion(Path.GetFileName(dir), out var parsed)
                        ? parsed
                        : new Version(0, 0, 0))
                .ThenByDescending(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
        catch
        {
            yield break;
        }

        foreach (var dir in dirs)
        {
            yield return dir;
            yield return Path.Combine(dir, "bin");
        }
    }

    private static string? ResolveGhostscriptDirectory(string directory)
    {
        if (HasGhostscriptBinaries(directory)) return directory;

        var bin = Path.Combine(directory, "bin");
        if (HasGhostscriptBinaries(bin)) return bin;

        return null;
    }

    private static bool HasGhostscriptBinaries(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory)) return false;

        var hasDll =
            File.Exists(Path.Combine(directory, "gsdll64.dll")) ||
            File.Exists(Path.Combine(directory, "gsdll32.dll"));

        return hasDll;
    }

    public static string? GetGhostscriptVersion()
    {
        var status = Status;
        if (status.GhostscriptDirectory is null) return null;

        var exe = File.Exists(Path.Combine(status.GhostscriptDirectory, "gswin64c.exe"))
            ? Path.Combine(status.GhostscriptDirectory, "gswin64c.exe")
            : Path.Combine(status.GhostscriptDirectory, "gswin32c.exe");

        if (!File.Exists(exe)) return null;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("--version");

            return RunVersionProbe(psi, timeoutMs: 1500);
        }
        catch
        {
            return null;
        }
    }

    internal static string? RunVersionProbe(ProcessStartInfo psi, int timeoutMs)
    {
        var result = BoundedProcessRunner.Run(
            psi,
            timeoutMs,
            BoundedProcessRunner.VersionProbeOutputLimitBytes,
            BoundedProcessRunner.VersionProbeOutputLimitBytes);
        if (result.Status != BoundedProcessStatus.Completed || result.ExitCode != 0)
            return null;

        var version = result.StandardOutput.Trim();
        return string.IsNullOrWhiteSpace(version) ? null : version;
    }
}

internal sealed record GhostscriptSelection(
    string? Directory,
    string Source,
    Version? Version,
    IReadOnlyList<string> Rejections);

public sealed record CodecRuntimeStatus(
    bool GhostscriptAvailable,
    string? GhostscriptDirectory,
    string GhostscriptSource,
    string MagickStatus,
    string DocumentStatus)
{
    /// <summary>Why one or more Ghostscript copies were passed over, or null when none were.</summary>
    public string? GhostscriptRejection { get; init; }

    // Built on each read so its text follows a language picked in Settings.
    public static CodecRuntimeStatus Unconfigured => new(
        GhostscriptAvailable: false,
        GhostscriptDirectory: null,
        GhostscriptSource: Strings.CodecRuntimeNotChecked,
        MagickStatus: Strings.CodecRuntimeMagickNotConfigured,
        DocumentStatus: Strings.CodecRuntimeDocumentNotChecked);
}
