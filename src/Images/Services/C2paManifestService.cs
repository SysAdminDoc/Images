using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Images.Localization;
using Microsoft.Extensions.Logging;

namespace Images.Services;

public static class C2paManifestService
{
    private const int ReadTimeoutMilliseconds = 10_000;

    // 0.28.0 is the first release that refuses a file changed after signing through a data hash
    // exclusion that doesn't match where the manifest sits (c2pa-rs #2653). Anything older isn't run.
    internal static readonly Version MinimumToolVersion = new(0, 28, 0);

    // From 0.28 on, c2patool loads these when they sit beside the settings file, without being
    // asked, and trusts every signer they name. Images never writes them, so one found there is
    // removed before each run.
    internal static readonly string[] AutoLoadedTrustFileNames =
    [
        "c2pa-trust-list.pem", "c2pa-trust-list-legacy.pem", "c2pa-trust-store.cfg", "c2pa-trust-allowed.sha256.txt"
    ];
    internal const string C2paTrustListFileName = "C2PA-TRUST-LIST.pem";
    internal const string InterimAnchorsFileName = "interim-anchors.pem";
    internal const string InterimAllowedFileName = "interim-allowed.pem";

    // Variables c2patool reads trust lists or settings from. A value left over in the user's
    // environment could point at a URL, so they're removed for every run.
    private static readonly string[] ToolEnvironmentOverrides =
    [
        "C2PATOOL_TRUST_ANCHORS", "C2PATOOL_ALLOWED_LIST", "C2PATOOL_TRUST_CONFIG",
        "C2PATOOL_TRUST_LIST_URI", "C2PATOOL_SETTINGS"
    ];

    // Tables 2 and 3 of the C2PA 2.2 specification. Every other code counts as a failure, which
    // covers the 58 codes of Table 4 and any code a newer tool adds.
    private static readonly HashSet<string> SuccessCodes = new(StringComparer.Ordinal)
    {
        "assertion.accessible", "assertion.bmffHash.match", "assertion.boxesHash.match",
        "assertion.collectionHash.match", "assertion.dataHash.match", "assertion.hashedURI.match",
        "assertion.multiAssetHash.match", "claimSignature.insideValidity", "claimSignature.validated",
        "ingredient.claimSignature.validated", "ingredient.manifest.validated",
        "signingCredential.ocsp.notRevoked", "signingCredential.trusted", "timeStamp.trusted",
        "timeStamp.validated"
    };

    private static readonly HashSet<string> InformationalCodes = new(StringComparer.Ordinal)
    {
        "algorithm.deprecated", "ingredient.unknownProvenance", "signingCredential.ocsp.inaccessible",
        "signingCredential.ocsp.skipped", "timeOfSigning.insideValidity", "timeOfSigning.outsideValidity",
        "timeStamp.malformed", "timeStamp.mismatch", "timeStamp.outsideValidity", "timeStamp.untrusted"
    };

    private const string UntrustedCode = "signingCredential.untrusted";

    // A CAWG identity assertion's failures affect only that assertion, as in c2pa-rs's
    // is_tolerated_manifest_failure_code: the manifest stays valid and the creator is unverified.
    private static readonly string[] IdentityFailurePrefixes = ["cawg.x509.", "cawg.identity."];
    private const string RevokedCode = "signingCredential.ocsp.revoked";
    private const string AlgorithmUnsupportedCode = "algorithm.unsupported";
    private const string TrustedCode = "signingCredential.trusted";
    private const string NoRemoteSettingsFileName = "c2patool-no-remote-settings.json";
    internal const string RunFolderName = "runs";
    internal const string NoRemoteSettingsJson = """
        {
          "version": 1,
          "verify": {
            "remote_manifest_fetch": false,
            "ocsp_fetch": false
          }
        }
        """;
    private static readonly ILogger _log = Log.Get(nameof(C2paManifestService));

    private static readonly HashSet<string> SupportedExtensionSet = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jpe", ".jfif",
        ".png",
        ".webp",
        ".avif",
        ".heic", ".heif",
        ".tiff", ".tif",
        // c2patool 0.29.1 reads a manifest from both (V140-291); a JPEG XL needs the container form.
        ".jxl",
        ".dng",
        ".gif",
        ".svg",
        ".mp4", ".mov",
        ".pdf",
    };

    public static C2paInspectionResult Read(string path)
        => Read(path, null, null);

    public static bool IsSupportedExtension(string extension)
        => SupportedExtensionSet.Contains(NormalizeExtension(extension));

    public static C2paExportHandoff PlanExportHandoff(string? sourcePath, string targetExtension)
        => PlanExportHandoff(
            sourcePath,
            targetExtension,
            readManifest: null,
            inspectRuntime: null,
            inspectWriter: null);

    internal static C2paExportHandoff PlanExportHandoff(
        string? sourcePath,
        string targetExtension,
        Func<string, C2paInspectionResult>? readManifest,
        Func<C2paToolRuntimeStatus>? inspectRuntime,
        Func<C2paExportWriterRuntimeStatus>? inspectWriter)
    {
        var targetExt = NormalizeExtension(targetExtension);
        if (string.IsNullOrEmpty(targetExt) || !SupportedExtensionSet.Contains(targetExt))
        {
            return C2paExportHandoff.Omitted(
                C2paExportReason.TargetFormatUnsupported,
                Strings.C2paExportOmittedSummary,
                Strings.Format(nameof(Strings.C2paExportTargetUnsupportedFormat), FormatExtension(targetExt)));
        }

        if (string.IsNullOrWhiteSpace(sourcePath))
        {
            return C2paExportHandoff.Omitted(
                C2paExportReason.SourcePathUnavailable,
                Strings.C2paExportNotWrittenSummary,
                Strings.C2paExportNoSourceFile);
        }

        string normalizedSourcePath;
        try
        {
            normalizedSourcePath = Path.GetFullPath(sourcePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            _log.LogWarning(ex, "Could not normalize C2PA export source path {Path}", sourcePath);
            return C2paExportHandoff.Omitted(
                C2paExportReason.SourcePathUnavailable,
                Strings.C2paExportNotWrittenSummary,
                Strings.C2paExportSourcePathInvalid);
        }

        if (!File.Exists(normalizedSourcePath))
        {
            return C2paExportHandoff.Omitted(
                C2paExportReason.SourceFileMissing,
                Strings.C2paExportNotWrittenSummary,
                Strings.C2paExportSourceMissing);
        }

        var sourceExt = NormalizeExtension(Path.GetExtension(normalizedSourcePath));
        if (!SupportedExtensionSet.Contains(sourceExt))
        {
            return C2paExportHandoff.Omitted(
                C2paExportReason.SourceFormatUnsupported,
                Strings.C2paExportNotWrittenSummary,
                Strings.Format(nameof(Strings.C2paExportSourceUnsupportedFormat), FormatExtension(sourceExt)));
        }

        var runtime = (inspectRuntime ?? C2paToolRuntime.Inspect)();
        if (!runtime.Available || string.IsNullOrWhiteSpace(runtime.ExecutablePath))
        {
            return C2paExportHandoff.Omitted(
                C2paExportReason.InspectionRuntimeUnavailable,
                Strings.C2paExportNotWrittenSummary,
                Strings.Format(nameof(Strings.C2paExportWillNotWriteFormat), runtime.StatusText),
                sourceInspection: null,
                inspectionRuntime: runtime);
        }

        var sourceInspection = readManifest is not null
            ? readManifest(normalizedSourcePath)
            : Read(normalizedSourcePath, runtime.ExecutablePath, processRunner: null);

        if (sourceInspection.Status == C2paStatus.NoManifest)
        {
            return C2paExportHandoff.Omitted(
                C2paExportReason.SourceHasNoManifest,
                Strings.C2paExportNotWrittenSummary,
                sourceInspection.CannotHoldCredentials
                    ? Strings.Format(nameof(Strings.C2paExportWillNotCreateFormat), sourceInspection.ErrorMessage)
                    : Strings.C2paExportNoSourceCredentials,
                sourceInspection,
                runtime);
        }

        if (sourceInspection.Status == C2paStatus.RuntimeUnavailable)
        {
            return C2paExportHandoff.Omitted(
                C2paExportReason.InspectionRuntimeUnavailable,
                Strings.C2paExportNotWrittenSummary,
                Strings.Format(nameof(Strings.C2paExportWillNotWriteFormat), sourceInspection.ErrorMessage ?? runtime.StatusText),
                sourceInspection,
                runtime);
        }

        if (sourceInspection.Status == C2paStatus.Error)
        {
            return C2paExportHandoff.Omitted(
                C2paExportReason.InspectionFailed,
                Strings.C2paExportNotWrittenSummary,
                Strings.Format(nameof(Strings.C2paExportInspectionFailedFormat), sourceInspection.ErrorMessage ?? Strings.C2paExportUnknownInspectionError),
                sourceInspection,
                runtime);
        }

        var writer = (inspectWriter ?? C2paExportWriterRuntimeStatus.NotConfigured)();
        if (!writer.Available)
        {
            var reason = writer.Source.Equals(Strings.C2paWriterNotConfiguredSource, StringComparison.OrdinalIgnoreCase)
                ? C2paExportReason.WriterNotConfigured
                : C2paExportReason.WriterRuntimeUnavailable;
            return C2paExportHandoff.Omitted(
                reason,
                Strings.C2paExportOmittedSummary,
                Strings.Format(nameof(Strings.C2paExportWillNotCopyStaleFormat), writer.StatusText),
                sourceInspection,
                runtime,
                writer);
        }

        if (!writer.Approved)
        {
            return C2paExportHandoff.Omitted(
                C2paExportReason.WriterNotApproved,
                Strings.C2paExportOmittedSummary,
                Strings.Format(nameof(Strings.C2paExportWriterNotApprovedFormat), writer.StatusText),
                sourceInspection,
                runtime,
                writer);
        }

        return new C2paExportHandoff(
            C2paExportAction.WriteWithRuntime,
            C2paExportReason.ReadyToWrite,
            Strings.C2paExportWillWriteSummary,
            Strings.Format(nameof(Strings.C2paExportHandedToWriterFormat), writer.Source),
            sourceInspection,
            runtime,
            writer);
    }

    internal static C2paInspectionResult Read(
        string path,
        string? executableOverride,
        Func<ProcessStartInfo, (int ExitCode, string Stdout, string Stderr)>? processRunner,
        string? trustListDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return C2paInspectionResult.NoManifest(Strings.C2paReadFileNotFound);

        var ext = Path.GetExtension(path);
        if (!SupportedExtensionSet.Contains(ext))
            return C2paInspectionResult.NoManifest(Strings.C2paReadFormatUnsupported);

        // c2patool reads a manifest only from the container form of JPEG XL. A bare codestream has
        // nowhere to keep one, which "none found" would hide.
        if (IsBareJpegXlCodestream(path))
            return C2paInspectionResult.NoManifest(Strings.C2paJxlCodestreamCannotHold) with { CannotHoldCredentials = true };

        var runtime = executableOverride is not null
            ? new C2paToolRuntimeStatus(true, executableOverride, "test", "c2patool " + MinimumToolVersion.ToString(3), null, "test")
            : C2paToolRuntime.Inspect();

        if (!runtime.Available || runtime.ExecutablePath is null)
            return C2paInspectionResult.RuntimeUnavailable(runtime.StatusText);

        if (IsTooOld(runtime.Version))
        {
            return C2paInspectionResult.RuntimeUnavailable(VersionOf(runtime.Version) is null
                ? Strings.Format(nameof(Strings.C2paReadToolVersionUnknownFormat), MinimumToolVersion)
                : Strings.Format(nameof(Strings.C2paReadToolTooOldFormat), runtime.Version, MinimumToolVersion));
        }

        try
        {
            var settingsPath = EnsureNoRemoteManifestSettingsFile();
            if (settingsPath is null)
            {
                return C2paInspectionResult.Error(
                    Strings.C2paReadSettingsUnavailable);
            }

            // c2patool runs in a container that can't open the user's folders (V140-334), so it
            // reads copies of the picture and the settings file in a folder made for this read.
            using var run = C2paToolRuntime.RunFolder.Create(Path.Combine(Path.GetDirectoryName(settingsPath)!, RunFolderName));
            var copy = new C2paRunFiles(path, run.Bring(path), run.Bring(settingsPath));
            var trustDirectory = trustListDirectory ?? Path.Combine(AppContext.BaseDirectory, "Codecs", "C2paTrust");
            var result = RunAndParse(copy, runtime.ExecutablePath, trustDirectory, C2paTrustListKind.C2pa, processRunner);
            if (result.TrustLevel == C2paTrustLevel.SignedUntrusted &&
                TrustListArguments(trustDirectory, C2paTrustListKind.Interim) is not null)
            {
                var interim = RunAndParse(copy, runtime.ExecutablePath, trustDirectory, C2paTrustListKind.Interim, processRunner);
                if (interim.TrustLevel == C2paTrustLevel.TrustedInterim)
                    return interim;
            }

            return result;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Failed to inspect C2PA manifest for {Path}", path);
            return C2paInspectionResult.Error(Strings.Format(nameof(Strings.C2paReadFailedFormat), ex.Message));
        }
    }

    /// <summary>
    /// Whether the file is a bare JPEG XL codestream (it starts FF 0A) rather than the container
    /// form (ISO BMFF boxes), the only JPEG XL that can carry a C2PA manifest.
    /// </summary>
    internal static bool IsBareJpegXlCodestream(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> signature = stackalloc byte[2];
            return stream.ReadAtLeast(signature, signature.Length, throwOnEndOfStream: false) == signature.Length &&
                   signature[0] == 0xFF && signature[1] == 0x0A;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // c2patool gets to say what it makes of a file that can't be opened here.
            return false;
        }
    }

    // The picture as the user knows it, and the copies c2patool is handed.
    private sealed record C2paRunFiles(string Path, string Picture, string Settings);

    private static C2paInspectionResult RunAndParse(
        C2paRunFiles files,
        string executablePath,
        string trustDirectory,
        C2paTrustListKind requestedList,
        Func<ProcessStartInfo, (int ExitCode, string Stdout, string Stderr)>? processRunner)
    {
        var path = files.Path;
        var trustArguments = TrustListArguments(trustDirectory, requestedList);
        var usedList = trustArguments is null ? C2paTrustListKind.None : requestedList;
        var psi = new ProcessStartInfo
        {
            FileName = executablePath,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        psi.ArgumentList.Add(NormalizePath(files.Picture));
        psi.ArgumentList.Add("--settings");
        psi.ArgumentList.Add(files.Settings);
        if (trustArguments is not null)
        {
            // c2patool reads a path that starts with a drive letter as a URL, so the lists are
            // named relative to their own folder.
            psi.WorkingDirectory = trustDirectory;
            foreach (var argument in trustArguments)
                psi.ArgumentList.Add(argument);
        }

        foreach (var name in ToolEnvironmentOverrides)
            psi.EnvironmentVariables.Remove(name);

        int exitCode;
        string stdout = "";
        string stderr = "";
        var stopwatch = Stopwatch.StartNew();

        try
        {
            if (processRunner is not null)
            {
                (exitCode, stdout, stderr) = processRunner(psi);
            }
            else
            {
                var result = C2paToolRuntime.Run(psi, ReadTimeoutMilliseconds, BoundedProcessRunner.OperationOutputLimitBytes);
                stdout = result.StandardOutput;
                stderr = result.StandardError;
                if (result.Status == BoundedProcessStatus.StartFailed)
                {
                    _log.LogWarning("Failed to start c2patool process for {Path}", path);
                    return C2paInspectionResult.Error(Strings.C2paReadStartFailed);
                }

                if (result.TimedOut)
                {
                    _log.LogWarning("c2patool timed out reading {Path}", path);
                    return C2paInspectionResult.Error(Strings.C2paReadTimedOut);
                }

                if (result.OutputLimitExceeded)
                {
                    _log.LogWarning("c2patool exceeded its output limit reading {Path}", path);
                    return C2paInspectionResult.Error(Strings.C2paReadOutputLimit);
                }

                exitCode = result.ExitCode ?? -1;
            }
        }
        finally
        {
            stopwatch.Stop();
            NetworkEgressService.Record(
                "process://c2patool/inspect",
                Strings.C2paEgressPurpose,
                Encoding.UTF8.GetByteCount(stdout) + Encoding.UTF8.GetByteCount(stderr),
                stopwatch.ElapsedMilliseconds);
        }

        if (exitCode != 0)
        {
            if (stderr.Contains("no claim found", StringComparison.OrdinalIgnoreCase) ||
                stderr.Contains("no manifest", StringComparison.OrdinalIgnoreCase) ||
                stdout.Contains("no claim found", StringComparison.OrdinalIgnoreCase))
            {
                return C2paInspectionResult.NoManifest(Strings.C2paReadNoCredentials);
            }

            _log.LogWarning(
                "c2patool exited with code {ExitCode} for {Path}: {Error}",
                exitCode,
                path,
                TrimToFirstLine(stderr));
            return C2paInspectionResult.Error(
                Strings.Format(nameof(Strings.C2paReadExitCodeFormat), exitCode, TrimToFirstLine(stderr)));
        }

        if (string.IsNullOrWhiteSpace(stdout))
            return C2paInspectionResult.NoManifest(Strings.C2paReadNoCredentials);

        return WithAssetSize(ParseManifestJson(stdout, usedList), path);
    }

    /// <summary>A region given in pixels is placed against the picture's own size, read only then.</summary>
    private static C2paInspectionResult WithAssetSize(C2paInspectionResult result, string path)
    {
        if (!result.Claims.Any(claim => claim.Regions.Any(region => !region.Percent)))
            return result;

        try
        {
            var header = ViewDecoder.Ping(path, null, Path.GetExtension(path));
            return result with { AssetSize = header.UprightSize };
        }
        catch (Exception ex) when (ex is DecodeHostException or ImageMagick.MagickException or IOException or UnauthorizedAccessException or InvalidDataException or InvalidOperationException)
        {
            _log.LogDebug(ex, "Could not read the size of {Path} for its C2PA regions", path);
            return result;
        }
    }

    private static string[]? TrustListArguments(string trustDirectory, C2paTrustListKind list)
    {
        if (list == C2paTrustListKind.C2pa)
        {
            return File.Exists(Path.Combine(trustDirectory, C2paTrustListFileName))
                ? ["trust", "--trust_anchors", C2paTrustListFileName]
                : null;
        }

        if (list != C2paTrustListKind.Interim || !File.Exists(Path.Combine(trustDirectory, InterimAnchorsFileName)))
            return null;

        return File.Exists(Path.Combine(trustDirectory, InterimAllowedFileName))
            ? ["trust", "--trust_anchors", InterimAnchorsFileName, "--allowed_list", InterimAllowedFileName]
            : ["trust", "--trust_anchors", InterimAnchorsFileName];
    }

    /// <summary>
    /// True when <paramref name="versionText"/> names a c2patool older than
    /// <see cref="MinimumToolVersion"/>, or names no version at all (V140-353): a tool that can't
    /// say which release it is might be one with the bugs the floor keeps out.
    /// </summary>
    internal static bool IsTooOld(string? versionText)
        => VersionOf(versionText) is not { } version || version < MinimumToolVersion;

    private static Version? VersionOf(string? versionText)
    {
        var match = Regex.Match(versionText ?? string.Empty, @"(\d+)\.(\d+)\.(\d+)");
        return match.Success &&
               int.TryParse(match.Groups[1].Value, out var major) &&
               int.TryParse(match.Groups[2].Value, out var minor) &&
               int.TryParse(match.Groups[3].Value, out var build)
            ? new Version(major, minor, build)
            : null;
    }

    internal static C2paInspectionResult ParseManifestJson(string json, C2paTrustListKind trustList = C2paTrustListKind.None)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
            });

            var root = doc.RootElement;
            var manifests = new List<C2paClaim>();
            var activeManifestLabel = TryGetString(root, "active_manifest");

            if (root.TryGetProperty("manifests", out var manifestsObj) &&
                manifestsObj.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in manifestsObj.EnumerateObject())
                {
                    var claim = ParseClaim(prop.Name, prop.Value);
                    if (claim is not null) manifests.Add(claim);
                }
            }
            else
            {
                var singleClaim = ParseClaim(activeManifestLabel ?? "unknown", root);
                if (singleClaim is not null) manifests.Add(singleClaim);
            }

            if (manifests.Count == 0)
                return C2paInspectionResult.NoManifest(Strings.C2paReadNoReadableClaims);

            var activeClaim = manifests.FirstOrDefault(m => m.Label == activeManifestLabel) ?? manifests[^1];

            var trustLevel = DetermineTrustLevel(root, activeClaim, trustList, out var identityUnverified);

            return new C2paInspectionResult(
                Status: C2paStatus.Found,
                TrustLevel: trustLevel,
                ActiveManifestLabel: activeManifestLabel,
                Claims: manifests,
                ErrorMessage: null,
                RawJson: json)
            {
                IdentityUnverified = identityUnverified,
            };
        }
        catch (JsonException ex)
        {
            _log.LogWarning(ex, "Failed to parse C2PA manifest JSON");
            return C2paInspectionResult.Error(Strings.Format(nameof(Strings.C2paReadParseFailedFormat), ex.Message));
        }
    }

    private static C2paClaim? ParseClaim(string label, JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;

        var title = TryGetString(element, "title") ?? TryGetString(element, "dc:title");
        var format = TryGetString(element, "format") ?? TryGetString(element, "dc:format");
        var instanceId = TryGetString(element, "instance_id") ?? TryGetString(element, "instanceID");
        var claimGenerator = TryGetString(element, "claim_generator") ??
                             TryGetString(element, "claim_generator_info", "name");

        string? signatureDate = null;
        if (element.TryGetProperty("signature_info", out var sigInfo))
        {
            signatureDate = TryGetString(sigInfo, "time") ??
                            TryGetString(sigInfo, "date");
        }

        string? signatureIssuer = null;
        if (element.TryGetProperty("signature_info", out var sigInfo2))
        {
            signatureIssuer = TryGetString(sigInfo2, "issuer") ??
                              TryGetString(sigInfo2, "cert_serial_number");
        }

        var assertions = new List<C2paAssertion>();
        C2paAiDisclosure? aiDisclosure = null;
        var regions = new List<C2paRegion>();
        if (element.TryGetProperty("assertions", out var assertionsArray) &&
            assertionsArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var assertionElem in assertionsArray.EnumerateArray())
            {
                var assertionLabel = TryGetString(assertionElem, "label") ?? "unknown";
                var summary = SummarizeAssertion(assertionLabel, assertionElem);
                assertions.Add(new C2paAssertion(assertionLabel, summary));
                if (assertionLabel.StartsWith("c2pa.ai-disclosure", StringComparison.OrdinalIgnoreCase) &&
                    assertionElem.TryGetProperty("data", out var disclosure))
                {
                    aiDisclosure ??= ParseAiDisclosure(disclosure);
                }

                C2paRegionReader.Collect(assertionLabel, assertionElem, regions);
            }
        }

        var ingredients = new List<C2paIngredient>();
        if (element.TryGetProperty("ingredients", out var ingredientsArray) &&
            ingredientsArray.ValueKind == JsonValueKind.Array)
        {
            foreach (var ingredientElem in ingredientsArray.EnumerateArray())
            {
                var ingredientTitle = TryGetString(ingredientElem, "title") ?? "unknown";
                var ingredientFormat = TryGetString(ingredientElem, "format");
                var relationship = TryGetString(ingredientElem, "relationship") ?? "unknown";
                ingredients.Add(new C2paIngredient(ingredientTitle, ingredientFormat, relationship));
            }
        }

        return new C2paClaim(
            Label: label,
            Title: title,
            Format: format,
            InstanceId: instanceId,
            ClaimGenerator: claimGenerator,
            SignatureDate: signatureDate,
            SignatureIssuer: signatureIssuer,
            Assertions: assertions,
            Ingredients: ingredients)
        {
            AiDisclosure = aiDisclosure,
            Regions = regions,
        };
    }

    /// <summary>
    /// V140-182: C2PA 2.4's AI disclosure (section 18.28): the model, its type and link, how much a
    /// person steered it, and arXiv subject codes. Only <c>modelType</c> is required.
    /// </summary>
    private static C2paAiDisclosure? ParseAiDisclosure(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object || TryGetString(data, "modelType") is not { } modelType)
            return null;

        var domains = data.TryGetProperty("scientificDomain", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Where(item => item.ValueKind == JsonValueKind.String).Select(item => item.GetString()!).Where(item => item.Length > 0).ToList()
            : [];
        return new C2paAiDisclosure(
            modelType,
            TryGetString(data, "modelName"),
            TryGetString(data, "modelIdentifier"),
            TryGetString(data, "contentProfile", "humanOversightLevel"),
            domains);
    }

    private static string SummarizeAssertion(string label, JsonElement element)
    {
        if (label.StartsWith("c2pa.actions", StringComparison.OrdinalIgnoreCase))
        {
            if (element.TryGetProperty("data", out var data) &&
                data.TryGetProperty("actions", out var actions) &&
                actions.ValueKind == JsonValueKind.Array)
            {
                var actionNames = new List<string>();
                foreach (var action in actions.EnumerateArray())
                {
                    var name = TryGetString(action, "action");
                    if (name is null) continue;
                    var words = DescribeAction(name);
                    actionNames.Add(TryGetString(action, "digitalSourceType") is { } source && !string.IsNullOrWhiteSpace(source)
                        ? Strings.Format(nameof(Strings.C2paActionSourceFormat), words, DescribeDigitalSourceType(source))
                        : words);
                }
                return actionNames.Count > 0
                    ? string.Join(", ", actionNames)
                    : Strings.C2paActionsRecorded;
            }
        }

        if (label.StartsWith("c2pa.hash", StringComparison.OrdinalIgnoreCase))
        {
            if (element.TryGetProperty("data", out var data))
            {
                var alg = TryGetString(data, "name") ?? TryGetString(data, "alg");
                return alg is not null ? Strings.Format(nameof(Strings.C2paHashFormat), alg) : Strings.C2paContentHash;
            }
        }

        if (label.StartsWith("stds.schema", StringComparison.OrdinalIgnoreCase) ||
            label.StartsWith("stds.exif", StringComparison.OrdinalIgnoreCase))
        {
            return Strings.C2paEmbeddedMetadata;
        }

        return label;
    }

    /// <summary>
    /// Plain words for a standard C2PA action (specification 2.5, which added c2pa.modified,
    /// c2pa.rendered and c2pa.reviewed and replaced c2pa.removed with c2pa.deleted). Any other
    /// action, a vendor's own included, shows as written.
    /// </summary>
    internal static string DescribeAction(string action) => action.Trim() switch
    {
        "c2pa.color_adjustments" => Strings.C2paActionColorAdjustments,
        "c2pa.converted" => Strings.C2paActionConverted,
        "c2pa.created" => Strings.C2paActionCreated,
        "c2pa.cropped" => Strings.C2paActionCropped,
        "c2pa.deleted" => Strings.C2paActionDeleted,
        "c2pa.drawing" => Strings.C2paActionDrawing,
        "c2pa.dubbed" => Strings.C2paActionDubbed,
        "c2pa.edited" => Strings.C2paActionEdited,
        "c2pa.edited.metadata" => Strings.C2paActionEditedMetadata,
        "c2pa.enhanced" => Strings.C2paActionEnhanced,
        "c2pa.filtered" => Strings.C2paActionFiltered,
        "c2pa.modified" => Strings.C2paActionModified,
        "c2pa.opened" => Strings.C2paActionOpened,
        "c2pa.orientation" => Strings.C2paActionOrientation,
        "c2pa.placed" => Strings.C2paActionPlaced,
        "c2pa.published" => Strings.C2paActionPublished,
        "c2pa.redacted" => Strings.C2paActionRedacted,
        "c2pa.removed" => Strings.C2paActionDeleted,
        "c2pa.rendered" => Strings.C2paActionRendered,
        "c2pa.repackaged" => Strings.C2paActionRepackaged,
        "c2pa.resized" => Strings.C2paActionResized,
        "c2pa.reviewed" => Strings.C2paActionReviewed,
        "c2pa.transcoded" => Strings.C2paActionTranscoded,
        "c2pa.translated" => Strings.C2paActionTranslated,
        "c2pa.trimmed" => Strings.C2paActionTrimmed,
        "c2pa.unknown" => Strings.C2paActionUnknown,
        "c2pa.watermarked" => Strings.C2paActionWatermarked,
        "c2pa.watermarked.bound" => Strings.C2paActionWatermarked,
        "c2pa.watermarked.unbound" => Strings.C2paActionWatermarked,
        _ => action,
    };

    /// <summary>
    /// The words for an IPTC digital source type (cv.iptc.org/newscodes/digitalsourcetype), the
    /// camera capture or generated media an action says the picture came from. A code without words
    /// here shows as the last part of its address.
    /// </summary>
    internal static string DescribeDigitalSourceType(string uri)
    {
        var code = uri.Trim().TrimEnd('/');
        code = code[(code.LastIndexOf('/') + 1)..];
        return DigitalSourceTypeKeys.TryGetValue(code, out var key) ? Strings.Get(key) : code;
    }

    private static readonly Dictionary<string, string> DigitalSourceTypeKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        ["digitalCapture"] = nameof(Strings.C2paSourceDigitalCapture),
        ["computationalCapture"] = nameof(Strings.C2paSourceComputationalCapture),
        ["negativeFilm"] = nameof(Strings.C2paSourceNegativeFilm),
        ["positiveFilm"] = nameof(Strings.C2paSourcePositiveFilm),
        ["print"] = nameof(Strings.C2paSourcePrint),
        ["humanEdits"] = nameof(Strings.C2paSourceHumanEdits),
        ["compositeCapture"] = nameof(Strings.C2paSourceCompositeCapture),
        ["algorithmicallyEnhanced"] = nameof(Strings.C2paSourceAlgorithmicallyEnhanced),
        ["digitalArt"] = nameof(Strings.C2paSourceDigitalArt),
        ["compositeSynthetic"] = nameof(Strings.C2paSourceCompositeSynthetic),
        ["trainedAlgorithmicMedia"] = nameof(Strings.C2paSourceTrainedAlgorithmicMedia),
        ["compositeWithTrainedAlgorithmicMedia"] = nameof(Strings.C2paSourceCompositeWithTrainedAlgorithmicMedia),
        ["algorithmicMedia"] = nameof(Strings.C2paSourceAlgorithmicMedia),
        ["screenCapture"] = nameof(Strings.C2paSourceScreenCapture),
    };

    private static C2paTrustLevel DetermineTrustLevel(
        JsonElement root,
        C2paClaim activeClaim,
        C2paTrustListKind trustList,
        out bool identityUnverified)
    {
        var failures = new HashSet<string>(StringComparer.Ordinal);
        var successes = new HashSet<string>(StringComparer.Ordinal);
        var reported = false;

        if (root.TryGetProperty("validation_results", out var results) &&
            results.ValueKind == JsonValueKind.Object &&
            results.TryGetProperty("activeManifest", out var active) &&
            active.ValueKind == JsonValueKind.Object)
        {
            reported = true;
            AddCodes(active, "failure", failures);
            AddCodes(active, "success", successes);
        }
        else if (root.TryGetProperty("validation_status", out var validation) &&
                 validation.ValueKind == JsonValueKind.Array)
        {
            // The older list mixes outcomes, so anything that isn't a known success or
            // informational code counts as a failure.
            reported = true;
            foreach (var status in validation.EnumerateArray())
            {
                if (TryGetString(status, "code") is not { } code) continue;
                if (SuccessCodes.Contains(code)) successes.Add(code);
                else if (!InformationalCodes.Contains(code)) failures.Add(code);
            }
        }

        var state = TryGetString(root, "validation_state");
        reported |= state is not null;
        identityUnverified = failures.Any(IsIdentityFailure);

        if (failures.Contains(RevokedCode))
            return C2paTrustLevel.Revoked;
        // V140-388: a signature made with an algorithm the validator doesn't know yet (C2PA 2.5's
        // ML-DSA, say) can't be checked either way, so it reads neither as tampered nor as valid.
        // c2patool may call that state Invalid too, so this comes first.
        var blocking = failures.Where(code => code != UntrustedCode && !IsIdentityFailure(code)).ToList();
        if (blocking.Count > 0 && blocking.All(code => code == AlgorithmUnsupportedCode))
            return C2paTrustLevel.Unverifiable;
        if (string.Equals(state, "Invalid", StringComparison.OrdinalIgnoreCase) ||
            failures.Any(code => code != UntrustedCode && !IsIdentityFailure(code)))
            return C2paTrustLevel.Invalid;
        if (failures.Contains(UntrustedCode))
            return C2paTrustLevel.SignedUntrusted;
        if (trustList != C2paTrustListKind.None &&
            (string.Equals(state, "Trusted", StringComparison.OrdinalIgnoreCase) || successes.Contains(TrustedCode)))
            return trustList == C2paTrustListKind.Interim ? C2paTrustLevel.TrustedInterim : C2paTrustLevel.Trusted;
        if (reported)
            return C2paTrustLevel.Signed;

        return activeClaim.SignatureIssuer is not null
            ? C2paTrustLevel.Signed
            : C2paTrustLevel.Present;
    }

    private static bool IsIdentityFailure(string code)
        => IdentityFailurePrefixes.Any(prefix => code.StartsWith(prefix, StringComparison.Ordinal));

    private static void AddCodes(JsonElement element, string propertyName, HashSet<string> codes)
    {
        if (!element.TryGetProperty(propertyName, out var list) || list.ValueKind != JsonValueKind.Array)
            return;

        foreach (var status in list.EnumerateArray())
        {
            if (TryGetString(status, "code") is { } code)
                codes.Add(code);
        }
    }

    private static string? TryGetString(JsonElement element, string propertyName)
    {
        if (element.TryGetProperty(propertyName, out var value) &&
            value.ValueKind == JsonValueKind.String)
        {
            return value.GetString();
        }
        return null;
    }

    private static string? TryGetString(JsonElement element, string property1, string property2)
    {
        if (element.TryGetProperty(property1, out var nested) &&
            nested.ValueKind == JsonValueKind.Object)
        {
            return TryGetString(nested, property2);
        }
        return null;
    }

    private static string TrimToFirstLine(string text)
    {
        var trimmed = text.Trim();
        var newline = trimmed.IndexOfAny(['\r', '\n']);
        return newline >= 0 ? trimmed[..newline] : trimmed;
    }

    private static string NormalizePath(string path)
    {
        try { return Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            _log.LogWarning(ex, "Could not normalize C2PA target path {Path}", path);
            return path;
        }
    }

    /// <summary>
    /// Writes the settings file c2patool runs with and clears the folder of trust files it would
    /// pick up on its own. Null when either can't be done, and the file is then not inspected.
    /// </summary>
    internal static string? EnsureNoRemoteManifestSettingsFile(string? directory = null)
    {
        try
        {
            var settingsDirectory = directory ?? AppStorage.TryGetAppDirectory("c2patool");
            if (settingsDirectory is null)
                return null;

            foreach (var name in AutoLoadedTrustFileNames)
            {
                var planted = Path.Combine(settingsDirectory, name);
                if (!File.Exists(planted))
                    continue;
                _log.LogWarning("Removing {Name} from the c2patool settings folder; Images didn't put it there", name);
                File.Delete(planted);
            }

            var settingsPath = Path.Combine(settingsDirectory, NoRemoteSettingsFileName);
            // No byte order mark: c2patool refuses a settings file that starts with one ("Could not
            // configure c2pa-rs"). Comparing bytes also rewrites a file an older build left with one.
            var expected = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(NoRemoteSettingsJson);
            if (!File.Exists(settingsPath) || !File.ReadAllBytes(settingsPath).AsSpan().SequenceEqual(expected))
                File.WriteAllBytes(settingsPath, expected);

            return settingsPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException or ArgumentException or NotSupportedException)
        {
            _log.LogWarning(ex, "Could not create c2patool no-network settings file");
            return null;
        }
    }

    private static string NormalizeExtension(string extension)
    {
        if (string.IsNullOrWhiteSpace(extension)) return string.Empty;
        var normalized = RenameService.NormalizeExtension(extension);
        return normalized.ToLowerInvariant();
    }

    private static string FormatExtension(string extension)
        => string.IsNullOrWhiteSpace(extension) ? Strings.C2paExportNoExtension : extension;
}

public enum C2paStatus
{
    Found,
    NoManifest,
    RuntimeUnavailable,
    Error,
}

public enum C2paTrustLevel
{
    Present,
    /// <summary>Signed, but no trust list was available to check the signer against.</summary>
    Signed,
    Invalid,
    SignedUntrusted,
    Trusted,
    TrustedInterim,
    Revoked,
    /// <summary>Signed with an algorithm the bundled validator can't check yet (V140-388).</summary>
    Unverifiable,
}

/// <summary>The trust list a c2patool run checked the signer against.</summary>
internal enum C2paTrustListKind
{
    None,
    C2pa,
    Interim,
}

public enum C2paExportAction
{
    Preserve,
    WriteWithRuntime,
    Omit,
}

public enum C2paExportReason
{
    PreservedSource,
    ReadyToWrite,
    SourcePathUnavailable,
    SourceFileMissing,
    SourceFormatUnsupported,
    TargetFormatUnsupported,
    SourceHasNoManifest,
    InspectionRuntimeUnavailable,
    InspectionFailed,
    WriterNotConfigured,
    WriterRuntimeUnavailable,
    WriterNotApproved,
}

public sealed record C2paInspectionResult(
    C2paStatus Status,
    C2paTrustLevel TrustLevel,
    string? ActiveManifestLabel,
    IReadOnlyList<C2paClaim> Claims,
    string? ErrorMessage,
    string? RawJson)
{
    public bool HasCredentials => Status == C2paStatus.Found && Claims.Count > 0;

    /// <summary>The picture's upright size, read when a region is given in pixels.</summary>
    public (int Width, int Height)? AssetSize { get; init; }

    /// <summary>A CAWG identity assertion failed, so the creator it names isn't verified.</summary>
    public bool IdentityUnverified { get; init; }

    /// <summary>The file has no place for a manifest at all, such as a bare JPEG XL codestream.</summary>
    public bool CannotHoldCredentials { get; init; }

    public static C2paInspectionResult NoManifest(string message) => new(
        Status: C2paStatus.NoManifest,
        TrustLevel: C2paTrustLevel.Present,
        ActiveManifestLabel: null,
        Claims: [],
        ErrorMessage: message,
        RawJson: null);

    public static C2paInspectionResult RuntimeUnavailable(string message) => new(
        Status: C2paStatus.RuntimeUnavailable,
        TrustLevel: C2paTrustLevel.Present,
        ActiveManifestLabel: null,
        Claims: [],
        ErrorMessage: message,
        RawJson: null);

    public static C2paInspectionResult Error(string message) => new(
        Status: C2paStatus.Error,
        TrustLevel: C2paTrustLevel.Present,
        ActiveManifestLabel: null,
        Claims: [],
        ErrorMessage: message,
        RawJson: null);
}

public sealed record C2paExportHandoff(
    C2paExportAction Action,
    C2paExportReason Reason,
    string Summary,
    string Detail,
    C2paInspectionResult? SourceInspection,
    C2paToolRuntimeStatus? InspectionRuntime,
    C2paExportWriterRuntimeStatus? WriterRuntime)
{
    public bool WillPreserve => Action == C2paExportAction.Preserve;
    public bool WillWrite => Action == C2paExportAction.WriteWithRuntime;
    public bool WillOmit => Action == C2paExportAction.Omit;
    public bool HasSourceCredentials => SourceInspection?.HasCredentials == true;
    public bool RequiresAttention => Action == C2paExportAction.Omit &&
                                     Reason is C2paExportReason.TargetFormatUnsupported
                                         or C2paExportReason.InspectionRuntimeUnavailable
                                         or C2paExportReason.InspectionFailed
                                         or C2paExportReason.WriterNotConfigured
                                         or C2paExportReason.WriterRuntimeUnavailable
                                         or C2paExportReason.WriterNotApproved;

    public static C2paExportHandoff Omitted(
        C2paExportReason reason,
        string summary,
        string detail,
        C2paInspectionResult? sourceInspection = null,
        C2paToolRuntimeStatus? inspectionRuntime = null,
        C2paExportWriterRuntimeStatus? writerRuntime = null)
        => new(
            C2paExportAction.Omit,
            reason,
            summary,
            detail,
            sourceInspection,
            inspectionRuntime,
            writerRuntime);

    public static C2paExportHandoff Preserved(string detail, C2paInspectionResult? sourceInspection = null)
        => new(
            C2paExportAction.Preserve,
            C2paExportReason.PreservedSource,
            Strings.C2paExportPreservedSummary,
            detail,
            sourceInspection,
            null,
            null);
}

public sealed record C2paExportWriterRuntimeStatus(
    bool Available,
    bool Approved,
    string Source,
    string StatusText)
{
    public static C2paExportWriterRuntimeStatus NotConfigured() => new(
        Available: false,
        Approved: false,
        Source: Strings.C2paWriterNotConfiguredSource,
        StatusText: Strings.C2paWriterNotConfiguredStatus);

    public static C2paExportWriterRuntimeStatus ApprovedRuntime(string source, string statusText) => new(
        Available: true,
        Approved: true,
        Source: source,
        StatusText: statusText);
}

public sealed record C2paClaim(
    string Label,
    string? Title,
    string? Format,
    string? InstanceId,
    string? ClaimGenerator,
    string? SignatureDate,
    string? SignatureIssuer,
    IReadOnlyList<C2paAssertion> Assertions,
    IReadOnlyList<C2paIngredient> Ingredients)
{
    public C2paAiDisclosure? AiDisclosure { get; init; }

    /// <summary>The parts of the picture the manifest says an action changed.</summary>
    public IReadOnlyList<C2paRegion> Regions { get; init; } = [];
}

public sealed record C2paAiDisclosure(
    string ModelType,
    string? ModelName,
    string? ModelIdentifier,
    string? HumanOversightLevel,
    IReadOnlyList<string> ScientificDomains);

public sealed record C2paAssertion(string Label, string Summary);

public sealed record C2paIngredient(string Title, string? Format, string Relationship);
