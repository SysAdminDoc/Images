using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

public static class C2paToolRuntime
{
    public const string EnvironmentVariable = "IMAGES_C2PATOOL_EXE";

    /// <summary>c2patool parses untrusted manifests, so it runs under this memory cap.</summary>
    internal const long MemoryLimitBytes = 1L * 1024 * 1024 * 1024;

    private const int VersionTimeoutMilliseconds = 3000;
    private static readonly ILogger _log = Log.Get(nameof(C2paToolRuntime));

    // The hash and version of each c2patool seen this session, until its size or write time changes.
    private static readonly ConcurrentDictionary<string, (long Length, DateTime LastWriteUtc, C2paToolRuntimeStatus Status)> Checked =
        new(StringComparer.OrdinalIgnoreCase);

    public static C2paToolRuntimeStatus Inspect()
        => Inspect(AppContext.BaseDirectory, Environment.GetEnvironmentVariable(EnvironmentVariable));

    internal static C2paToolRuntimeStatus Inspect(
        string baseDirectory,
        string? environmentExecutablePath,
        Func<string, string?>? versionReader = null,
        Func<string, string?>? hasher = null)
    {
        var location = ResolveExecutable(baseDirectory, environmentExecutablePath);
        if (location is null)
        {
            if (!string.IsNullOrWhiteSpace(environmentExecutablePath))
            {
                return C2paToolRuntimeStatus.Missing(
                    Strings.Format(nameof(Strings.C2paToolOverrideMissingFormat), EnvironmentVariable, NormalizePath(environmentExecutablePath)));
            }

            return C2paToolRuntimeStatus.Missing(
                Strings.Format(nameof(Strings.C2paToolNotInstalledFormat), EnvironmentVariable));
        }

        var stamp = FileStamp(location.ExecutablePath);
        if (stamp is { } current &&
            Checked.TryGetValue(location.ExecutablePath, out var seen) &&
            seen.Length == current.Length &&
            seen.LastWriteUtc == current.LastWriteUtc &&
            seen.Status.Source == location.Source)
        {
            return seen.Status;
        }

        var sha256 = (hasher ?? GetSha256)(location.ExecutablePath);
        var version = (versionReader ?? TryReadVersion)(location.ExecutablePath);
        var status = new C2paToolRuntimeStatus(
            Available: true,
            ExecutablePath: location.ExecutablePath,
            Source: location.Source,
            Version: version,
            Sha256: sha256,
            StatusText: Strings.Format(nameof(Strings.C2paToolAvailableFormat), location.Source));
        // A probe that failed, perhaps only because the PC was busy, is tried again next time.
        if (stamp is { } stamped && version is not null)
            Checked[location.ExecutablePath] = (stamped.Length, stamped.LastWriteUtc, status);
        return status;
    }

    private static (long Length, DateTime LastWriteUtc)? FileStamp(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return (file.Length, file.LastWriteTimeUtc);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            _log.LogDebug(ex, "Could not read the size and write time of c2patool {Path}", path);
            return null;
        }
    }

    /// <summary>
    /// Runs c2patool offline in an AppContainer of its own (V140-334) and inside a job: one
    /// process, <see cref="MemoryLimitBytes"/> of memory, and ended if Images exits. It reads its
    /// own folder and the working directory it's given, and nothing else of the user's, so the
    /// picture it reads is a copy in a <see cref="RunFolder"/>. The program must be given by its
    /// full path. One that can't be started there comes back as <see cref="BoundedProcessStatus.StartFailed"/>.
    /// </summary>
    internal static BoundedProcessResult Run(ProcessStartInfo psi, int timeoutMilliseconds, int outputLimitBytes)
    {
        try
        {
            using var job = ChildProcessJob.Create(MemoryLimitBytes, OfflineSandbox.C2pa);
            var programFolder = Path.GetDirectoryName(psi.FileName)!;
            OfflineSandbox.C2pa.Allow(programFolder, FileSystemRights.ReadAndExecute);
            if (string.IsNullOrEmpty(psi.WorkingDirectory))
                psi.WorkingDirectory = programFolder;
            else
                OfflineSandbox.C2pa.Allow(psi.WorkingDirectory, FileSystemRights.ReadAndExecute);
            return BoundedProcessRunner.Run(psi, timeoutMilliseconds, outputLimitBytes, outputLimitBytes, job: job);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            _log.LogWarning(ex, "c2patool could not start offline");
            return new BoundedProcessResult(BoundedProcessStatus.StartFailed, null, string.Empty, ex.Message);
        }
    }

    /// <summary>
    /// A folder for one read, which only c2patool's container and Images can open: a copy of the
    /// picture and of the settings file go in, since the container can't read the user's folders.
    /// c2patool also loads trust files that sit beside its settings file, and none are put here.
    /// </summary>
    internal sealed class RunFolder : IDisposable
    {
        private const string Prefix = "run-";
        private static readonly TimeSpan Lifetime = TimeSpan.FromDays(1);

        private RunFolder(string folder) => Folder = folder;

        public string Folder { get; }

        /// <summary>Makes the folder in <paramref name="root"/>, after removing any a crash left there.</summary>
        public static RunFolder Create(string root)
        {
            Prune(root);
            var run = new RunFolder(Path.Combine(root, Prefix + Guid.NewGuid().ToString("N")));
            Directory.CreateDirectory(run.Folder);
            try
            {
                OfflineSandbox.C2pa.Allow(run.Folder, FileSystemRights.Modify);
                return run;
            }
            catch
            {
                run.Dispose();
                throw;
            }
        }

        /// <summary>Copies a file in under its own name, so what c2patool reports reads the same.</summary>
        public string Bring(string sourcePath)
        {
            var copy = Path.Combine(Folder, Path.GetFileName(sourcePath));
            File.Copy(sourcePath, copy);
            File.SetAttributes(copy, FileAttributes.Normal);
            return copy;
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Folder, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.LogDebug(ex, "c2patool run folder {Folder} is left for the next prune", Folder);
            }
        }

        private static void Prune(string root)
        {
            try
            {
                if (!Directory.Exists(root))
                    return;
                foreach (var folder in Directory.EnumerateDirectories(root, Prefix + "*"))
                {
                    if (DateTime.UtcNow - Directory.GetCreationTimeUtc(folder) > Lifetime)
                        Directory.Delete(folder, recursive: true);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log.LogDebug(ex, "An old c2patool run folder could not be removed");
            }
        }
    }

    internal static C2paToolRuntimeLocation? ResolveExecutable(
        string baseDirectory,
        string? environmentExecutablePath)
    {
        if (!string.IsNullOrWhiteSpace(environmentExecutablePath))
        {
            var overridePath = NormalizePath(environmentExecutablePath);
            return File.Exists(overridePath)
                ? new C2paToolRuntimeLocation(overridePath, EnvironmentVariable)
                : null;
        }

        foreach (var candidate in AppLocalCandidates(baseDirectory))
        {
            if (File.Exists(candidate))
                return new C2paToolRuntimeLocation(candidate, "app-local Codecs\\C2paTool");
        }

        return null;
    }

    public static string? GetSha256(string executablePath)
    {
        try
        {
            using var stream = File.OpenRead(executablePath);
            return Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            _log.LogWarning(ex, "Could not compute SHA-256 for c2patool runtime {Path}", executablePath);
            return null;
        }
    }

    private static IEnumerable<string> AppLocalCandidates(string baseDirectory)
    {
        var root = string.IsNullOrWhiteSpace(baseDirectory)
            ? AppContext.BaseDirectory
            : baseDirectory;

        yield return Path.Combine(root, "Codecs", "C2paTool", "c2patool.exe");
        yield return Path.Combine(root, "codecs", "c2patool", "c2patool.exe");
        yield return Path.Combine(root, "C2paTool", "c2patool.exe");
    }

    private static string NormalizePath(string path)
    {
        try
        {
            return Path.GetFullPath(path.Trim().Trim('"'));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            _log.LogWarning(ex, "Could not normalize c2patool path {Path}", path);
            return path.Trim().Trim('"');
        }
    }

    private static string? TryReadVersion(string executablePath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = executablePath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("--version");

            var result = Run(psi, VersionTimeoutMilliseconds, BoundedProcessRunner.VersionProbeOutputLimitBytes);
            if (result.Status != BoundedProcessStatus.Completed || result.ExitCode != 0)
            {
                _log.LogWarning("c2patool version probe failed with status {Status}: {Path}", result.Status, executablePath);
                return null;
            }

            var output = (result.StandardOutput + Environment.NewLine + result.StandardError).Trim();
            if (string.IsNullOrWhiteSpace(output)) return null;

            var firstLine = output
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim())
                .FirstOrDefault(line => line.Length > 0);
            return firstLine;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Could not read c2patool version: {Path}", executablePath);
            return null;
        }
    }
}

internal sealed record C2paToolRuntimeLocation(string ExecutablePath, string Source);

public sealed record C2paToolRuntimeStatus(
    bool Available,
    string? ExecutablePath,
    string Source,
    string? Version,
    string? Sha256,
    string StatusText)
{
    public static C2paToolRuntimeStatus Missing(string statusText) => new(
        Available: false,
        ExecutablePath: null,
        Source: Strings.ExternalToolSourceNotFound,
        Version: null,
        Sha256: null,
        StatusText: statusText);
}
