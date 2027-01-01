using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Images.Localization;

namespace Images.Services;

public enum ExportEncoderKind
{
    Oxipng,
    Cwebp,
    Avifenc,
    Cjxl,
}

public enum ExportEncoderHashState
{
    NotStaged,
    Matches,
    Mismatch,
    Unreadable,
}

/// <summary>One pinned encoder release from <c>Codecs\Encoders\encoders.json</c>.</summary>
public sealed record ExportEncoderPin(
    ExportEncoderKind Kind,
    string Name,
    string Format,
    string Extension,
    string Version,
    string License,
    string Executable,
    string ExecutableSha256,
    string VersionArgument,
    string? Needs = null);

public sealed record ExportEncoderStatus(
    ExportEncoderPin Pin,
    string? ExecutablePath,
    ExportEncoderHashState HashState,
    string? Sha256,
    string? Version)
{
    /// <summary>Staged and byte-for-byte the pinned release, so export may run it.</summary>
    public bool Available => HashState == ExportEncoderHashState.Matches && ExecutablePath is not null;

    /// <summary>One line for the diagnostics reports, which the release gate checks.</summary>
    public string StateText
    {
        get
        {
            var fallback = Strings.Format(nameof(Strings.ExportEncoderMagickFallbackFormat), Pin.Format);
            return HashState switch
            {
                ExportEncoderHashState.Matches => $"available for {Pin.Format} export",
                ExportEncoderHashState.Mismatch => $"hash mismatch, not used; {fallback}",
                ExportEncoderHashState.Unreadable => $"unreadable, not used; {fallback}",
                _ => $"not staged; {fallback}",
            };
        }
    }
}

/// <summary>A pinned quality-score tool from the "metrics" list of <c>encoders.json</c>.</summary>
public sealed record ExportMetricPin(string Name, string Executable, string ExecutableSha256);

/// <summary>
/// Finds the optional export encoders staged under <c>Codecs\Encoders</c> next to the app. An
/// encoder counts only when its SHA-256 matches the pin embedded in this assembly; PATH is never
/// searched and nothing is downloaded. Everything else falls back to Magick.NET.
/// </summary>
public static class ExportEncoderRuntime
{
    public const string BundleFolder = "Codecs\\Encoders";

    private const string PinsResourceName = "Images.Codecs.Encoders.encoders.json";
    private const int VersionTimeoutMilliseconds = 1500;

    private static readonly Lazy<IReadOnlyList<ExportEncoderPin>> EmbeddedPins = new(LoadEmbeddedPins);
    private static readonly Lazy<IReadOnlyDictionary<string, ExportMetricPin>> EmbeddedMetricPins =
        new(() => ParseMetricPins(ReadEmbeddedPinsJson()));
    private static readonly ConcurrentDictionary<string, CachedHash> HashCache = new(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyList<ExportEncoderPin> Pins => EmbeddedPins.Value;

    public static ExportEncoderKind? KindForExtension(string? extension)
        => (extension ?? "").Trim().ToLowerInvariant() switch
        {
            ".png" => ExportEncoderKind.Oxipng,
            ".webp" => ExportEncoderKind.Cwebp,
            ".avif" => ExportEncoderKind.Avifenc,
            ".jxl" => ExportEncoderKind.Cjxl,
            _ => null,
        };

    public static ExportEncoderStatus Inspect(ExportEncoderKind kind)
        => Inspect(kind, AppContext.BaseDirectory, readVersion: false);

    public static IReadOnlyList<ExportEncoderStatus> InspectAll(bool readVersions)
        => Pins.Select(pin => Inspect(pin.Kind, AppContext.BaseDirectory, readVersions)).ToList();

    internal static ExportEncoderStatus Inspect(
        ExportEncoderKind kind,
        string baseDirectory,
        bool readVersion,
        Func<string, string, string?>? versionReader = null,
        IReadOnlyList<ExportEncoderPin>? pins = null)
    {
        var pin = (pins ?? Pins).First(candidate => candidate.Kind == kind);
        var root = string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory;
        var path = Path.Combine(root, "Codecs", "Encoders", pin.Executable);
        if (!File.Exists(path))
            return new ExportEncoderStatus(pin, null, ExportEncoderHashState.NotStaged, null, null);

        var sha256 = GetCachedSha256(path);
        if (sha256 is null)
            return new ExportEncoderStatus(pin, path, ExportEncoderHashState.Unreadable, null, null);

        if (!sha256.Equals(pin.ExecutableSha256, StringComparison.OrdinalIgnoreCase))
            return new ExportEncoderStatus(pin, path, ExportEncoderHashState.Mismatch, sha256, null);

        // A binary that isn't the pinned one is never started, not even for --version.
        var version = readVersion ? (versionReader ?? TryReadVersion)(path, pin.VersionArgument) : null;
        return new ExportEncoderStatus(pin, path, ExportEncoderHashState.Matches, sha256, version);
    }

    internal static string? GetSha256(Stream stream)
    {
        try
        {
            return Convert.ToHexStringLower(SHA256.HashData(stream));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    internal static IReadOnlyList<ExportEncoderPin> ParsePins(string json)
    {
        using var document = JsonDocument.Parse(json);
        var pins = new List<ExportEncoderPin>();
        foreach (var encoder in document.RootElement.GetProperty("encoders").EnumerateArray())
        {
            var name = encoder.GetProperty("name").GetString() ?? "";
            pins.Add(new ExportEncoderPin(
                Kind: ParseKind(name),
                Name: name,
                Format: encoder.GetProperty("format").GetString() ?? "",
                Extension: encoder.GetProperty("extension").GetString() ?? "",
                Version: encoder.GetProperty("version").GetString() ?? "",
                License: encoder.GetProperty("license").GetString() ?? "",
                Executable: encoder.GetProperty("executable").GetString() ?? "",
                ExecutableSha256: (encoder.GetProperty("executableSha256").GetString() ?? "").ToLowerInvariant(),
                VersionArgument: encoder.GetProperty("versionArgument").GetString() ?? "--version",
                Needs: encoder.TryGetProperty("needs", out var needs) ? needs.GetString() : null));
        }

        return pins;
    }

    private static ExportEncoderKind ParseKind(string name)
        => name switch
        {
            "oxipng" => ExportEncoderKind.Oxipng,
            "cwebp" => ExportEncoderKind.Cwebp,
            "avifenc" => ExportEncoderKind.Avifenc,
            "cjxl" => ExportEncoderKind.Cjxl,
            _ => throw new InvalidDataException(Strings.Format(nameof(Strings.ExportEncoderUnknownPinFormat), name)),
        };

    private static IReadOnlyList<ExportEncoderPin> LoadEmbeddedPins() => ParsePins(ReadEmbeddedPinsJson());

    private static string ReadEmbeddedPinsJson()
    {
        using var stream = typeof(ExportEncoderRuntime).Assembly.GetManifestResourceStream(PinsResourceName)
            ?? throw new InvalidOperationException(Strings.Format(nameof(Strings.ExportEncoderMissingResourceFormat), PinsResourceName));
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    /// <summary>
    /// V50-23: the path of a staged quality-score tool (the "metrics" pins), only when its SHA-256
    /// matches the pin. Like the encoders, a binary that isn't the pinned one is never started.
    /// </summary>
    internal static string? FindPinnedMetric(string name, string? baseDirectory = null)
    {
        if (!EmbeddedMetricPins.Value.TryGetValue(name, out var pin))
            return null;

        var root = string.IsNullOrWhiteSpace(baseDirectory) ? AppContext.BaseDirectory : baseDirectory;
        var path = Path.Combine(root, "Codecs", "Encoders", pin.Executable);
        return File.Exists(path) && string.Equals(GetCachedSha256(path), pin.ExecutableSha256, StringComparison.OrdinalIgnoreCase)
            ? path
            : null;
    }

    internal static IReadOnlyDictionary<string, ExportMetricPin> ParseMetricPins(string json)
    {
        using var document = JsonDocument.Parse(json);
        var pins = new Dictionary<string, ExportMetricPin>(StringComparer.Ordinal);
        if (!document.RootElement.TryGetProperty("metrics", out var metrics))
            return pins;

        foreach (var metric in metrics.EnumerateArray())
        {
            var name = metric.GetProperty("name").GetString() ?? "";
            pins[name] = new ExportMetricPin(
                name,
                metric.GetProperty("executable").GetString() ?? "",
                (metric.GetProperty("executableSha256").GetString() ?? "").ToLowerInvariant());
        }

        return pins;
    }

    // The export window asks on every extension change; hash each staged file once per size and time.
    private static string? GetCachedSha256(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (HashCache.TryGetValue(path, out var cached) &&
                cached.Length == info.Length &&
                cached.LastWriteTimeUtc == info.LastWriteTimeUtc)
            {
                return cached.Sha256;
            }

            using var stream = File.OpenRead(path);
            var sha256 = GetSha256(stream);
            if (sha256 is not null)
                HashCache[path] = new CachedHash(info.Length, info.LastWriteTimeUtc, sha256);
            return sha256;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static string? TryReadVersion(string executablePath, string versionArgument)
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
            psi.ArgumentList.Add(versionArgument);

            var result = BoundedProcessRunner.Run(
                psi,
                VersionTimeoutMilliseconds,
                BoundedProcessRunner.VersionProbeOutputLimitBytes,
                BoundedProcessRunner.VersionProbeOutputLimitBytes);
            if (result.Status != BoundedProcessStatus.Completed || result.ExitCode != 0)
                return null;

            return (result.StandardOutput + Environment.NewLine + result.StandardError)
                .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
                .Select(line => line.Trim())
                .FirstOrDefault(line => line.Length > 0);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            return null;
        }
    }

    private sealed record CachedHash(long Length, DateTime LastWriteTimeUtc, string Sha256);
}
