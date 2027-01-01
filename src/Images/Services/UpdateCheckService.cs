using System.IO;
using System.Buffers;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

/// <summary>
/// P-04: pull-only update check against the GitHub Releases API. No account, no telemetry, no
/// server-side record. The charter line is "network-egress transparency" — every call writes
/// its URL + byte count + duration to the structured log so P-03's visible-pane gets a real
/// event source when it lands.
/// </summary>
public static class UpdateCheckService
{
    private const string ReleasesApiUrl = "https://api.github.com/repos/SysAdminDoc/Images/releases/latest";
    private const string ReleasesHtmlUrl = "https://github.com/SysAdminDoc/Images/releases/latest";
    // A ceiling against a runaway answer, not a size budget: the answer carries the whole release
    // body, and v0.2.33's notes alone made it 85,637 bytes, past the 64 KB cap this replaced.
    private const int MaxReleaseResponseBytes = 1024 * 1024;
    private const int MaxStateFileBytes = 16 * 1024;

    private static readonly HttpClient _http = CreateHttpClient();
    private static readonly Microsoft.Extensions.Logging.ILogger _log = Log.Get("Images.Updates");

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(8),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"Images/{AppInfo.Current.DisplayVersion} (+https://github.com/SysAdminDoc/Images)");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    public sealed record CheckResult(
        bool NewerAvailable,
        string? LatestTag,
        string? LatestHtmlUrl,
        string? Error,
        bool ShouldUpdateLastChecked)
    {
        /// <summary>The answer's size in bytes, when the check got far enough to know it.</summary>
        public long? ResponseBytes { get; init; }
    }

    /// <summary>
    /// V140-375: the last check that ran, whether or not it advanced <see cref="LastCheckedUtc"/>,
    /// so --system-info and the support bundle can show a check that keeps failing.
    /// </summary>
    public sealed record CheckAttempt(DateTime CheckedUtc, string? Error, string? LatestTag, long? ResponseBytes);

    /// <summary>
    /// Query the latest release tag. Compares semantic-ish strings — returns newer-available if
    /// the tag's "v0.1.N" parses to a strictly greater tuple than our current version. Any
    /// failure (timeout, network, 404) returns <see cref="CheckResult.Error"/> non-null instead
    /// of throwing; caller toasts the error.
    /// </summary>
    public static async Task<CheckResult> CheckAsync(CancellationToken ct = default)
    {
        var result = await CheckAsync(_http, () => DateTime.UtcNow, ct).ConfigureAwait(false);
        WriteLastAttemptToFile(StateFilePath(), new CheckAttempt(DateTime.UtcNow, result.Error, result.LatestTag, result.ResponseBytes));
        return result;
    }

    internal static async Task<CheckResult> CheckAsync(HttpClient http, Func<DateTime> utcNow, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(utcNow);

        var startedAt = utcNow();
        try
        {
            _log.LogInformation("update-check: GET {Url}", ReleasesApiUrl);
            using var resp = await http.GetAsync(ReleasesApiUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            var contentLength = resp.Content.Headers.ContentLength;
            if (contentLength is > MaxReleaseResponseBytes)
            {
                var rejectedMs = (int)(utcNow() - startedAt).TotalMilliseconds;
                _log.LogInformation(
                    "update-check: {Status} {Bytes} bytes in {Ms} ms",
                    (int)resp.StatusCode,
                    contentLength,
                    rejectedMs);
                NetworkEgressService.Record(
                    ReleasesApiUrl,
                    Strings.UpdateCheckNetworkPurpose,
                    contentLength.Value,
                    rejectedMs);
                return CompletedCheck(false, null, null, Strings.UpdateCheckResponseTooLarge) with { ResponseBytes = contentLength };
            }

            if (!resp.IsSuccessStatusCode)
            {
                var failedMs = (int)(utcNow() - startedAt).TotalMilliseconds;
                var failedBytes = contentLength ?? 0;
                _log.LogInformation(
                    "update-check: {Status} {Bytes} bytes in {Ms} ms",
                    (int)resp.StatusCode,
                    failedBytes,
                    failedMs);
                NetworkEgressService.Record(
                    ReleasesApiUrl,
                    Strings.UpdateCheckNetworkPurpose,
                    failedBytes,
                    failedMs);
                return CompletedCheck(false, null, null,
                    Strings.Format(nameof(Strings.UpdateCheckHttpStatusFormat), (int)resp.StatusCode)) with { ResponseBytes = contentLength };
            }

            var (release, bytesRead) = await ReadReleaseJsonAsync(resp.Content, ct).ConfigureAwait(false);
            var ms = (int)(utcNow() - startedAt).TotalMilliseconds;
            _log.LogInformation("update-check: {Status} {Bytes} bytes in {Ms} ms", (int)resp.StatusCode, bytesRead, ms);
            NetworkEgressService.Record(ReleasesApiUrl, Strings.UpdateCheckNetworkPurpose, bytesRead, ms);
            if (release?.TagName is null)
                return CompletedCheck(false, null, null, Strings.UpdateCheckMissingTag) with { ResponseBytes = bytesRead };

            var latest = ParseVersionTag(release.TagName);
            var current = ParseVersionTag("v" + AppInfo.Current.DisplayVersion);
            if (latest is null || current is null)
                return CompletedCheck(false, release.TagName, release.HtmlUrl, Strings.UpdateCheckVersionParseFailed)
                    with { ResponseBytes = bytesRead };

            var newer = CompareVersion(latest.Value, current.Value) > 0;
            return CompletedCheck(newer, release.TagName, NormalizeTrustedReleaseUrl(release.HtmlUrl), null) with { ResponseBytes = bytesRead };
        }
        catch (TaskCanceledException)
        {
            return TransientFailure("timed out");
        }
        catch (HttpRequestException ex)
        {
            return TransientFailure($"network: {ex.Message}");
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "update-check unexpected failure");
            return TransientFailure(Strings.Format(nameof(Strings.UpdateCheckUnexpectedFormat), ex.Message));
        }
    }

    private static CheckResult CompletedCheck(bool newerAvailable, string? latestTag, string? latestHtmlUrl, string? error)
        => new(newerAvailable, latestTag, latestHtmlUrl, error, ShouldUpdateLastChecked: true);

    private static CheckResult TransientFailure(string error)
        => new(false, null, null, error, ShouldUpdateLastChecked: false);

    public static void RecordLastCheckedIfAppropriate(CheckResult result)
        => RecordLastCheckedIfAppropriate(result, value => LastCheckedUtc = value, () => DateTime.UtcNow);

    internal static void RecordLastCheckedIfAppropriate(
        CheckResult result,
        Action<DateTime?> writeLastCheckedUtc,
        Func<DateTime> utcNow)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(writeLastCheckedUtc);
        ArgumentNullException.ThrowIfNull(utcNow);

        if (result.ShouldUpdateLastChecked)
            writeLastCheckedUtc(utcNow());
    }

    private static async Task<(GitHubRelease? Release, long BytesRead)> ReadReleaseJsonAsync(HttpContent content, CancellationToken ct)
    {
        if (content.Headers.ContentLength is > MaxReleaseResponseBytes)
            throw new InvalidOperationException(Strings.UpdateCheckResponseTooLarge);

        await using var input = await content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var bounded = new MemoryStream(capacity: Math.Min(MaxReleaseResponseBytes, 4096));
        var buffer = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            while (true)
            {
                var read = await input.ReadAsync(buffer.AsMemory(0, buffer.Length), ct).ConfigureAwait(false);
                if (read == 0) break;
                if (bounded.Length + read > MaxReleaseResponseBytes)
                    throw new InvalidOperationException(Strings.UpdateCheckResponseTooLarge);
                bounded.Write(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        bounded.Position = 0;
        var release = await JsonSerializer.DeserializeAsync(bounded, ReleaseJsonContext.Default.GitHubRelease, ct).ConfigureAwait(false);
        return (release, bounded.Length);
    }

    private static (int major, int minor, int patch)? ParseVersionTag(string tag)
    {
        var s = tag.TrimStart('v', 'V');
        var parts = s.Split('.');
        if (parts.Length < 3) return null;
        if (!int.TryParse(parts[0], out var major)) return null;
        if (!int.TryParse(parts[1], out var minor)) return null;
        // Patch may have a pre-release suffix — strip anything after the first non-digit.
        var patchStr = new string(parts[2].TakeWhile(char.IsDigit).ToArray());
        if (!int.TryParse(patchStr, out var patch)) return null;
        return (major, minor, patch);
    }

    private static int CompareVersion((int major, int minor, int patch) a, (int major, int minor, int patch) b)
    {
        if (a.major != b.major) return a.major.CompareTo(b.major);
        if (a.minor != b.minor) return a.minor.CompareTo(b.minor);
        return a.patch.CompareTo(b.patch);
    }

    private static string NormalizeTrustedReleaseUrl(string? htmlUrl)
    {
        if (!Uri.TryCreate(htmlUrl, UriKind.Absolute, out var uri))
            return ReleasesHtmlUrl;

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return ReleasesHtmlUrl;

        if (!string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
            return ReleasesHtmlUrl;

        var path = uri.AbsolutePath.TrimEnd('/');
        if (path.Equals("/SysAdminDoc/Images/releases/latest", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("/SysAdminDoc/Images/releases/tag/", StringComparison.OrdinalIgnoreCase))
            return uri.AbsoluteUri;

        return ReleasesHtmlUrl;
    }

    /// <summary>
    /// Persist + check the "last update check" timestamp. Skip the network call if we checked
    /// within the last 24 h. Manual invocations (UI button) bypass this gate.
    /// </summary>
    public static DateTime? LastCheckedUtc
    {
        get
        {
            return ReadLastCheckedUtcFromFile(StateFilePath());
        }
        set
        {
            WriteLastCheckedUtcToFile(StateFilePath(), value);
        }
    }

    /// <summary>The last check that ran (V140-375), or null before the first one.</summary>
    public static CheckAttempt? LastAttempt => ReadStateFromFile(StateFilePath())?.LastAttempt;

    internal static DateTime? ReadLastCheckedUtcFromFile(string? path)
        => ReadStateFromFile(path)?.LastCheckedUtc;

    internal static CheckAttempt? ReadLastAttemptFromFile(string? path)
        => ReadStateFromFile(path)?.LastAttempt;

    private static UpdateState? ReadStateFromFile(string? path)
    {
        try
        {
            if (path is null) return null;
            if (!File.Exists(path)) return null;
            var info = new FileInfo(path);
            if (info.Length > MaxStateFileBytes)
            {
                _log.LogWarning("update-check: ignoring oversized state file {Path} ({Bytes} bytes)", path, info.Length);
                return null;
            }

            var json = BoundedTextFileReader.ReadUtf8(path, MaxStateFileBytes, Strings.UpdateCheckStateLabel);
            return JsonSerializer.Deserialize(json, UpdateStateJsonContext.Default.UpdateState);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "update-check: could not read state file");
            return null;
        }
    }

    internal static void WriteLastCheckedUtcToFile(string? path, DateTime? value)
        => WriteStateToFile(path, state => state with { LastCheckedUtc = value });

    internal static void WriteLastAttemptToFile(string? path, CheckAttempt attempt)
        => WriteStateToFile(path, state => state with { LastAttempt = attempt });

    // Each write keeps the other field, so recording an attempt never resets the 24-hour gate.
    private static void WriteStateToFile(string? path, Func<UpdateState, UpdateState> change)
    {
        try
        {
            if (path is null) return;
            lock (StateLock)
            {
                var state = change(ReadStateFromFile(path) ?? new UpdateState(null));
                WriteStateAtomically(path, JsonSerializer.Serialize(state, UpdateStateJsonContext.Default.UpdateState));
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "update-check: could not write state file");
        }
    }

    private static readonly object StateLock = new();

    private static void WriteStateAtomically(string path, string json)
    {
        var directory = Path.GetDirectoryName(path)
            ?? throw new IOException(Strings.UpdateCheckStateNoDirectory);
        Directory.CreateDirectory(directory);
        var tempPath = Path.Combine(directory, $".update-check-{Guid.NewGuid():N}.json.tmp");
        try
        {
            File.WriteAllText(tempPath, json);
            if (File.Exists(path))
                File.Replace(tempPath, path, null);
            else
                File.Move(tempPath, path);
        }
        finally
        {
            try
            {
                if (File.Exists(tempPath)) File.Delete(tempPath);
            }
            catch (Exception ex)
            {
                _log.LogDebug(ex, "update-check: could not delete temp state file {Path}", tempPath);
            }
        }
    }

    private static string? StateFilePath()
    {
        var dir = AppStorage.TryGetAppDirectory();
        return dir is null ? null : Path.Combine(dir, "update-check.json");
    }

    public static bool IsDueForBackgroundCheck()
    {
        // Respect user opt-out first — a disabled setting silently skips the network call.
        return IsDueForBackgroundCheck(
            SettingsService.Instance.GetBool(Keys.UpdateCheckEnabled, defaultValue: false),
            LastCheckedUtc,
            DateTime.UtcNow);
    }

    internal static bool IsDueForBackgroundCheck(bool optedIn, DateTime? last, DateTime utcNow)
    {
        if (!optedIn)
            return false;

        if (last is null) return true;
        if (last.Value > utcNow + TimeSpan.FromMinutes(5))
        {
            _log.LogWarning("update-check: ignoring future last-checked timestamp {LastCheckedUtc}", last.Value);
            return true;
        }

        return (utcNow - last.Value) >= TimeSpan.FromHours(24);
    }

    public static bool OptedIn
    {
        get => SettingsService.Instance.GetBool(Keys.UpdateCheckEnabled, defaultValue: false);
        set => SettingsService.Instance.SetBool(Keys.UpdateCheckEnabled, value);
    }
}

internal sealed class GitHubRelease
{
    [JsonPropertyName("tag_name")] public string? TagName { get; set; }
    [JsonPropertyName("html_url")] public string? HtmlUrl { get; set; }
    [JsonPropertyName("name")]     public string? Name { get; set; }
}

[JsonSerializable(typeof(GitHubRelease))]
internal partial class ReleaseJsonContext : JsonSerializerContext { }

internal sealed record UpdateState(DateTime? LastCheckedUtc, UpdateCheckService.CheckAttempt? LastAttempt = null);

[JsonSerializable(typeof(UpdateState))]
internal partial class UpdateStateJsonContext : JsonSerializerContext { }
