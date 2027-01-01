using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;
using ImageMagick;
using Images.Localization;

namespace Images.Services;

public static class CodecCapabilityService
{
    public sealed record CodecCapabilitySummary(
        string OpenTitle,
        string OpenDetail,
        string ExportTitle,
        string ExportDetail,
        string DocumentTitle,
        string DocumentDetail,
        bool DocumentReady);

    /// <summary>
    /// Per-family row of the capability matrix surfaced in About and the <c>--codec-report</c>
    /// CLI. Boolean fields use ternary semantics: <c>true</c> = supported, <c>false</c> = not
    /// supported by this build, <c>null</c> = not applicable to the family.
    /// </summary>
    public sealed record CapabilityRow(
        string Family,
        int OpenCount,
        int ExportCount,
        bool? Animation,
        bool? MultiPage,
        bool? Metadata,
        string Runtime,
        string Notes);

    public sealed record DependencyProvenanceRow(
        string Name,
        string Kind,
        string Source,
        string Version,
        string? Path,
        string? Sha256,
        string AdvisoryStatus,
        string Action);

    /// <summary>
    /// Compact runtime/provenance snapshot — used by About and <c>--system-info</c>. None of
    /// the values are derived at the call site; callers display whatever is here.
    /// </summary>
    public sealed record RuntimeProvenance(
        string AppVersion,
        string Runtime,
        string OperatingSystem,
        string ProcessArchitecture,
        string AppDirectory,
        string MagickVersion,
        string MagickNetRuntimeVersion,
        string ImageMagickVersion,
        string SqliteRuntimeVersion,
        string? MagickAssemblyPath,
        MagickSecurityPolicyReport MagickPolicy,
        string SharpCompressVersion,
        string? SharpCompressAssemblyPath,
        bool GhostscriptAvailable,
        string? GhostscriptDirectory,
        string GhostscriptSource,
        string? GhostscriptVersion,
        string? GhostscriptDllPath,
        string? GhostscriptDllSha256,
        bool JpegTranAvailable,
        string? JpegTranExecutablePath,
        string JpegTranSource,
        string? JpegTranVersion,
        string? JpegTranSha256,
        string JpegTranStatus,
        bool C2paToolAvailable,
        string? C2paToolExecutablePath,
        string C2paToolSource,
        string? C2paToolVersion,
        string? C2paToolSha256,
        string C2paToolStatus)
    {
        /// <summary>Why one or more Ghostscript copies were passed over, or null when none were.</summary>
        public string? GhostscriptRejection { get; init; }

        /// <summary>Decoders compiled into Magick.Native and their reviewed floors.</summary>
        public IReadOnlyList<DecoderVersion> Decoders { get; init; } = [];

        /// <summary>OS build with its update revision.</summary>
        public string? OsBuild { get; init; }

        /// <summary>WindowsCodecs.dll file version, or null when it could not be read.</summary>
        public Version? WindowsCodecsVersion { get; init; }

        /// <summary>Installed Microsoft Store codec extensions and their reviewed floors.</summary>
        public IReadOnlyList<WindowsCodecPackage> WindowsCodecPackages { get; init; } = [];
    }

    public static string BuildOverviewText()
        => Strings.Format(
            nameof(Strings.CodecOverviewFormat),
            SupportedImageFormats.Extensions.Count,
            ImageExportService.ExportExtensions.Length);

    public static CodecCapabilitySummary BuildSummary()
    {
        var codec = CodecRuntime.Status;
        var writableExports = CountWritableExportFormats();
        var documentReady = codec.GhostscriptAvailable && MagickSecurityPolicy.DocumentDelegatesEnabled;
        var ghostscriptDetail = documentReady
            ? Strings.Format(nameof(Strings.CodecPDFEPSPSAndAIFormat), CodecRuntime.GetGhostscriptVersion() ?? codec.GhostscriptSource)
            : codec.GhostscriptRejection is null
                ? Strings.DiagnosticsGhostscriptRequired
                : Strings.Format(nameof(Strings.CodecPDFEPSPSAndAIFormat2), NativeRuntimeVersionService.MinimumGhostscriptVersion, codec.GhostscriptRejection);

        return new CodecCapabilitySummary(
            Strings.CodecBroadOpenSupport,
            Strings.Format(nameof(Strings.CodecExtensionsAcrossCommonImagesArchiveFormat), SupportedImageFormats.Extensions.Count),
            Strings.CodecFormatAwareExport,
            Strings.Format(nameof(Strings.CodecVerifiedWritableTargetsAreAvailableFormat), writableExports),
            documentReady ? Strings.CodecDocumentPreviewsReady : Strings.CodecDocumentPreviewsNeedGhostscript,
            ghostscriptDetail,
            documentReady);
    }

    public static string BuildDocumentStatusText()
    {
        var codec = CodecRuntime.Status;
        return codec.GhostscriptAvailable && MagickSecurityPolicy.DocumentDelegatesEnabled
            ? Strings.Format(nameof(Strings.CodecGhostscriptEnabledOtherDelegatesDisabledFormat), CodecRuntime.GetGhostscriptVersion() ?? codec.GhostscriptSource)
            : Strings.CodecGhostscriptNotBundledOrInstalled;
    }

    public static RuntimeProvenance BuildProvenance()
    {
        var info = AppInfo.Current;
        var status = CodecRuntime.Status;
        var jpegTran = JpegTranRuntime.Inspect();
        var c2paTool = C2paToolRuntime.Inspect();
        var nativeVersions = NativeRuntimeVersionService.Current;
        var sharpCompress = Path.Combine(AppContext.BaseDirectory, "SharpCompress.dll");
        return new RuntimeProvenance(
            AppVersion: $"Images {info.DisplayVersion} ({info.ProductVersion})",
            Runtime: info.RuntimeDescription,
            OperatingSystem: info.OsDescription,
            ProcessArchitecture: System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
            AppDirectory: AppContext.BaseDirectory,
            MagickVersion: CodecRuntime.GetMagickAssemblyVersion(),
            MagickNetRuntimeVersion: nativeVersions.MagickNetVersion,
            ImageMagickVersion: nativeVersions.ImageMagickVersion,
            SqliteRuntimeVersion: nativeVersions.SqliteVersion,
            MagickAssemblyPath: CodecRuntime.GetMagickAssemblyPath(),
            MagickPolicy: MagickSecurityPolicy.Inspect(status.GhostscriptAvailable, status.GhostscriptSource),
            SharpCompressVersion: GetSharpCompressAssemblyVersion(sharpCompress),
            SharpCompressAssemblyPath: File.Exists(sharpCompress) ? sharpCompress : null,
            GhostscriptAvailable: status.GhostscriptAvailable,
            GhostscriptDirectory: status.GhostscriptDirectory,
            GhostscriptSource: status.GhostscriptSource,
            GhostscriptVersion: status.GhostscriptAvailable ? CodecRuntime.GetGhostscriptVersion() : null,
            GhostscriptDllPath: CodecRuntime.GetGhostscriptDllPath(),
            GhostscriptDllSha256: CodecRuntime.GetGhostscriptDllSha256(),
            JpegTranAvailable: jpegTran.Available,
            JpegTranExecutablePath: jpegTran.ExecutablePath,
            JpegTranSource: jpegTran.Source,
            JpegTranVersion: jpegTran.Version,
            JpegTranSha256: jpegTran.Sha256,
            JpegTranStatus: jpegTran.StatusText,
            C2paToolAvailable: c2paTool.Available,
            C2paToolExecutablePath: c2paTool.ExecutablePath,
            C2paToolSource: c2paTool.Source,
            C2paToolVersion: c2paTool.Version,
            C2paToolSha256: c2paTool.Sha256,
            C2paToolStatus: c2paTool.StatusText)
        {
            GhostscriptRejection = status.GhostscriptRejection,
            Decoders = NativeRuntimeVersionService.Decoders,
            OsBuild = WindowsCodecInventory.OsBuild(),
            WindowsCodecsVersion = WicJpegSecurityPolicy.Current.FileVersion,
            WindowsCodecPackages = WindowsCodecInventory.Current,
        };
    }

    internal static DependencyProvenanceRow PlaceNamesRow(ReverseGeocodeService places)
        => new(
            Name: "Place names (GeoNames)",
            Kind: Strings.CodecBundledData,
            Source: "GeoNames cities5000, https://www.geonames.org/, CC BY 4.0; refreshed by scripts/Prepare-GeoNamesBundle.ps1 (dates and hashes in Codecs\\GeoNames\\PROVENANCE.txt)",
            Version: places.IsAvailable ? Strings.Format(nameof(Strings.CodecPlacesFormat), places.PlaceCount) : Strings.CodecNotBundled,
            Path: places.IsAvailable ? places.IndexPath : null,
            Sha256: TrySha256(places.IsAvailable ? places.IndexPath : null),
            AdvisoryStatus: places.IsAvailable
                ? Strings.CodecOKPlaceNamesComeFrom
                : Strings.CodecUnavailablePhotosShowGPSCoordinates,
            Action: Strings.CodecContainsDataFromGeoNamesHttps);

    /// <summary>
    /// One row per Natural Earth shape file the photo map reads, with the staged file's SHA-256 so a
    /// release can be checked against the pins in scripts/Prepare-NaturalEarthBundle.ps1.
    /// </summary>
    internal static IEnumerable<DependencyProvenanceRow> MapShapeRows(string folder)
    {
        foreach (var file in new[] { NaturalEarthShapes.LandFile, NaturalEarthShapes.CountriesFile, NaturalEarthShapes.StatesFile })
        {
            var path = Path.Combine(folder, file);
            var staged = File.Exists(path);
            yield return new(
                Name: $"Map shapes: {Path.GetFileNameWithoutExtension(file)}",
                Kind: Strings.CodecBundledData,
                Source: "Natural Earth 1:50m, https://www.naturalearthdata.com/; staged by scripts/Prepare-NaturalEarthBundle.ps1 (dates and hashes in Codecs\\NaturalEarth\\PROVENANCE.txt)",
                Version: staged ? MapShapeVersion(path) : Strings.CodecNotBundled,
                Path: staged ? path : null,
                Sha256: TrySha256(staged ? path : null),
                AdvisoryStatus: staged ? Strings.CodecOKTheMapDrawsThisLayer : Strings.CodecUnavailableMapShowsPinsOnly,
                Action: Strings.CodecStageMapShapesBeforeRelease);
        }
    }

    private static string MapShapeVersion(string shapePath)
    {
        var versionFile = Path.ChangeExtension(shapePath, ".VERSION.txt");
        try
        {
            return File.Exists(versionFile) ? File.ReadAllText(versionFile).Trim() : Strings.CodecUnknown;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Strings.CodecUnknown;
        }
    }

    internal static string WindowsCodecsVersionText(RuntimeProvenance provenance)
    {
        var parts = new List<string>
        {
            Strings.Format(nameof(Strings.CodecOsBuildFormat), provenance.OsBuild ?? Strings.CodecUnknown),
            $"WindowsCodecs.dll {provenance.WindowsCodecsVersion?.ToString() ?? Strings.CodecUnknown}"
        };
        parts.AddRange(provenance.WindowsCodecPackages.Select(package => $"{package.DisplayName} {package.Summary}"));
        return string.Join("; ", parts);
    }

    internal static string DecoderAdvisoryStatus(IReadOnlyList<DecoderVersion> decoders)
    {
        if (decoders.Count == 0)
            return Strings.CodecNeedsReviewTheDecoderVersions;

        var below = decoders.Where(decoder => !decoder.Supported).ToArray();
        return below.Length == 0
            ? Strings.CodecOKEveryDecoderIsAt
            : Strings.Format(
                nameof(Strings.CodecDecodersBelowFloorFormat),
                string.Join(", ", below.Select(decoder => Strings.Format(nameof(Strings.CodecDecoderBelowFloorFormat), decoder.Library, decoder.DisplayVersion, decoder.Minimum))));
    }

    public static IReadOnlyList<DependencyProvenanceRow> BuildDependencyProvenanceRows()
        => BuildDependencyProvenanceRows(BuildProvenance(), OcrCapabilityService.GetStatus());

    internal static IReadOnlyList<DependencyProvenanceRow> BuildDependencyProvenanceRows(
        RuntimeProvenance provenance,
        OcrCapabilityService.OcrCapabilityStatus ocrStatus)
    {
        ArgumentNullException.ThrowIfNull(provenance);
        ArgumentNullException.ThrowIfNull(ocrStatus);
        var modelSnapshot = new ModelManagerService().GetSnapshot();

        return
        [
            new(
                Name: ".NET Desktop Runtime",
                Kind: Strings.ModelManagerRuntimeSection,
                Source: "Microsoft .NET support policy: https://dotnet.microsoft.com/en-us/platform/support/policy/dotnet-core",
                Version: provenance.Runtime,
                Path: System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(),
                Sha256: null,
                AdvisoryStatus: Strings.CodecNETServicingComesFromMicrosoft,
                Action: Strings.CodecUpdateTheBuildImageRuntime),

            new(
                Name: "Magick.NET-Q16-HDRI-AnyCPU / Magick.NET.Core",
                Kind: "NuGet",
                Source: "NuGet: https://www.nuget.org/packages/Magick.NET-Q16-HDRI-AnyCPU; releases: https://github.com/dlemstra/Magick.NET/releases",
                Version: provenance.MagickVersion,
                Path: provenance.MagickAssemblyPath,
                Sha256: TrySha256(provenance.MagickAssemblyPath),
                AdvisoryStatus: IsVersionAtLeast(provenance.MagickVersion, 14, 11, 0)
                    ? Strings.CodecOKCurrentVersionIsAbove
                    : Strings.CodecNeedsReviewVersionIsBelow,
                Action: Strings.CodecKeepMagickNETPackageVersions),

            new(
                Name: "Magick.NET security policy",
                Kind: "Policy",
                Source: "App-enforced Magick.NET resource, delegate, and write-target gate: docs/codec-support-policy.md",
                Version: provenance.MagickPolicy.EnforcementText,
                Path: null,
                Sha256: null,
                AdvisoryStatus: Strings.Format(nameof(Strings.CodecResourceLimitsReadPolicyFormat), provenance.MagickPolicy.ResourceLimitSummary, provenance.MagickPolicy.ReadPolicySummary, provenance.MagickPolicy.DocumentDelegateStatus),
                Action: Strings.Format(nameof(Strings.CodecBlockedWriteTargetsKeepDocumentFormat), provenance.MagickPolicy.BlockedWriteSummary)),

            new(
                Name: "Native ImageMagick / SQLite",
                Kind: Strings.CodecNativeRuntime,
                Source: "Loaded runtime APIs: MagickNET.ImageMagickVersion and SELECT sqlite_version()",
                Version: Strings.Format(nameof(Strings.CodecSQLiteFormat), provenance.MagickNetRuntimeVersion, provenance.ImageMagickVersion, provenance.SqliteRuntimeVersion),
                Path: null,
                Sha256: null,
                AdvisoryStatus: NativeRuntimeVersionsAreSupported(provenance)
                    ? Strings.Format(nameof(Strings.CodecOKImageMagickIsAtOrFormat), NativeRuntimeVersionService.MinimumImageMagickVersion, SqliteConnectionPolicy.MinimumRuntimeVersion)
                    : Strings.Format(nameof(Strings.CodecNeedsReviewRequireImageMagickAndFormat), NativeRuntimeVersionService.MinimumImageMagickVersion, SqliteConnectionPolicy.MinimumRuntimeVersion),
                Action: Strings.CodecKeepNativePayloadsAlignedWith),

            new(
                Name: "Decoders inside Magick.NET",
                Kind: Strings.CodecNativeRuntime,
                Source: "Loaded runtime API: MagickFormatInfo.Version of the coder each library serves; floors in docs/codec-support-policy.md",
                Version: provenance.Decoders.Count == 0
                    ? Strings.CodecNotProbed
                    : string.Join("; ", provenance.Decoders.Select(decoder => $"{decoder.Library} {decoder.DisplayVersion}")),
                Path: null,
                Sha256: null,
                AdvisoryStatus: DecoderAdvisoryStatus(provenance.Decoders),
                Action: Strings.CodecRaiseAFloorWheneverA),

            new(
                Name: "Windows codec extensions",
                Kind: Strings.CodecOSRuntime,
                Source: "Local package catalog (PackageManager) and WindowsCodecs.dll; Microsoft Security Response Center advisories",
                Version: WindowsCodecsVersionText(provenance),
                Path: null,
                Sha256: null,
                AdvisoryStatus: WindowsCodecInventory.AdvisoryStatus(provenance.WindowsCodecPackages, provenance.OsBuild),
                Action: Strings.CodecKeepWindowsUpdateCurrentAnd),

            PlaceNamesRow(ReverseGeocodeService.Shared),

            .. MapShapeRows(NaturalEarthShapes.DefaultFolder),

            new(
                Name: "SharpCompress",
                Kind: "NuGet",
                Source: "NuGet: https://www.nuget.org/packages/SharpCompress; advisories: https://github.com/adamhathcock/sharpcompress/security/advisories",
                Version: provenance.SharpCompressVersion,
                Path: provenance.SharpCompressAssemblyPath,
                Sha256: TrySha256(provenance.SharpCompressAssemblyPath),
                AdvisoryStatus: IsVersionAtLeast(provenance.SharpCompressVersion, 0, 51, 0)
                    ? Strings.CodecOKSharpCompressFloor
                    : Strings.CodecNeedsUpgradeSharpCompress,
                Action: Strings.CodecKeepSharpCompressAtFloor),

            new(
                Name: "Ghostscript",
                Kind: Strings.CodecOptionalRuntime,
                Source: $"Resolver: {provenance.GhostscriptSource}; Artifex releases: https://ghostscript.com/releases/; CVE index: https://ghostscript.com/releases/cve/index.html",
                Version: provenance.GhostscriptVersion ?? (provenance.GhostscriptAvailable ? Strings.DiagnosticsVersionUnavailable : Strings.CodecNotLoaded),
                Path: provenance.GhostscriptDllPath ?? provenance.GhostscriptDirectory,
                Sha256: provenance.GhostscriptDllSha256,
                AdvisoryStatus: provenance.GhostscriptAvailable
                    ? Strings.CodecRuntimePresentCompareVersionAnd
                    : Strings.CodecNotLoadedDocumentVectorPreview,
                Action: provenance.GhostscriptAvailable
                    ? Strings.CodecKeepBundledLicenseSourceChecksum
                    : Strings.CodecInstallGhostscriptSetIMAGESGHOSTSCRIPT),

            new(
                Name: "jpegtran",
                Kind: Strings.CodecOptionalRuntime,
                Source: "libjpeg-turbo releases: https://github.com/libjpeg-turbo/libjpeg-turbo/releases; policy: docs/lossless-jpeg-transform-policy.md",
                Version: provenance.JpegTranVersion ?? (provenance.JpegTranAvailable ? Strings.DiagnosticsVersionUnavailable : Strings.CodecNotLoaded),
                Path: provenance.JpegTranExecutablePath,
                Sha256: provenance.JpegTranSha256,
                AdvisoryStatus: provenance.JpegTranAvailable
                    ? Strings.CodecRuntimePresentVerifyHashLicense
                    : Strings.CodecOptionalChildProcessRuntimeIs,
                Action: provenance.JpegTranAvailable
                    ? Strings.CodecMatchThisBinaryToThe
                    : Strings.CodecStageApprovedLibjpegTurboJpegtran),

            new(
                Name: "c2patool",
                Kind: Strings.CodecOptionalRuntime,
                Source: "C2PA content credentials CLI: https://github.com/contentauth/c2patool; spec: https://c2pa.org",
                Version: provenance.C2paToolVersion ?? (provenance.C2paToolAvailable ? Strings.DiagnosticsVersionUnavailable : Strings.CodecNotLoaded),
                Path: provenance.C2paToolExecutablePath,
                Sha256: provenance.C2paToolSha256,
                AdvisoryStatus: provenance.C2paToolAvailable
                    ? Strings.CodecRuntimePresentC2PAContentCredential
                    : Strings.CodecOptionalChildProcessRuntimeIs2,
                Action: provenance.C2paToolAvailable
                    ? Strings.CodecC2PAProvenanceShowsWhoCreated
                    : Strings.CodecPlaceAnApprovedC2patoolBinary),

            new(
                Name: "Windows.Media.Ocr",
                Kind: Strings.CodecOSRuntime,
                Source: "Windows OCR API: https://learn.microsoft.com/en-us/uwp/api/windows.media.ocr",
                Version: ocrStatus.IsAvailable ? ocrStatus.LanguageSummary : Strings.CodecNoOCRLanguageInstalled,
                Path: null,
                Sha256: null,
                AdvisoryStatus: Strings.CodecOSManagedWindowsAPIAnd,
                Action: ocrStatus.IsAvailable
                    ? Strings.CodecNoActionNeededUnlessAdditional
                    : Strings.CodecInstallAWindowsOCRLanguage),

            new(
                Name: "Windows ML / ONNX Runtime",
                Kind: "NuGet",
                Source: "NuGet: https://www.nuget.org/packages/Microsoft.Windows.AI.MachineLearning; Windows ML: https://learn.microsoft.com/windows/ai/new-windows-ml/overview",
                Version: GetOnnxRuntimeVersion(),
                Path: GetOnnxRuntimeAssemblyPath(),
                Sha256: TrySha256(GetOnnxRuntimeAssemblyPath()),
                AdvisoryStatus: Strings.Format(nameof(Strings.CodecSelectedPathWindowsMLRegistersFormat), OnnxRuntimeService.ProviderDetail),
                Action: Strings.CodecKeepTheWindowsMLRuntime),

            new(
                Name: "AI inference runtime",
                Kind: Strings.ModelManagerRuntimeSection,
                Source: "Windows ML: https://learn.microsoft.com/en-us/windows/ai/new-windows-ml/overview; execution providers: https://learn.microsoft.com/en-us/windows/ai/new-windows-ml/supported-execution-providers",
                Version: modelSnapshot.Runtime.PreferredBackend,
                Path: null,
                Sha256: null,
                AdvisoryStatus: modelSnapshot.Runtime.StatusText,
                Action: modelSnapshot.Runtime.WindowsMlReferenced || modelSnapshot.Runtime.OnnxDirectMlReferenced
                    ? Strings.CodecKeepRuntimePackageVersionsVisible
                    : Strings.CodecInferencePackagesAreStillDisabled),

            new(
                Name: "Local model registry",
                Kind: Strings.MetadataGenerationModel,
                Source: "Approved sources include https://huggingface.co/Qdrant/clip-ViT-B-32-vision and https://huggingface.co/opencv/face_detection_yunet; no automatic downloads.",
                Version: modelSnapshot.RegistrySummary,
                Path: modelSnapshot.ModelRoot ?? BuildAppDataPath("models"),
                Sha256: null,
                AdvisoryStatus: Strings.CodecModelFilesMustBeUser,
                Action: modelSnapshot.ReadyCount > 0
                    ? Strings.CodecKeepModelHashesPinnedAnd
                    : Strings.CodecOpenModelManagerDownloadManually)
        ];
    }

    /// <summary>
    /// Per-format-family capability matrix. Rows align with how Images groups extensions in
    /// <see cref="SupportedImageFormats"/>; the boolean facets describe what the current
    /// runtime can actually do — open, animate, navigate multi-page, read metadata, export
    /// — together with the underlying decoder/runtime and any caveats.
    /// </summary>
    public static IReadOnlyList<CapabilityRow> BuildCapabilityMatrix()
    {
        var status = CodecRuntime.Status;
        var rows = new List<CapabilityRow>
        {
            new(
                Family: Strings.CodecCommonImages,
                OpenCount: SupportedImageFormats.CommonExtensions.Length,
                ExportCount: WritableCountIn(SupportedImageFormats.CommonExtensions),
                Animation: true,
                MultiPage: true,
                Metadata: true,
                Runtime: Strings.CodecWICPrimaryMagickNETFallback,
                Notes: Strings.CodecAnimatedGIFAPNGAnimatedWebP),

            new(
                Family: Strings.CodecDesignAndProduction,
                OpenCount: SupportedImageFormats.DesignExtensions.Length,
                ExportCount: WritableCountIn(SupportedImageFormats.DesignExtensions),
                Animation: false,
                MultiPage: true,
                Metadata: true,
                Runtime: "Magick.NET",
                Notes: Strings.CodecPSDPSBLayersFlattenOn),

            new(
                Family: Strings.CodecPortableAndScientific,
                OpenCount: SupportedImageFormats.PortableAndScientificExtensions.Length,
                ExportCount: WritableCountIn(SupportedImageFormats.PortableAndScientificExtensions),
                Animation: false,
                MultiPage: true,
                Metadata: true,
                Runtime: "Magick.NET",
                Notes: Strings.CodecDICOMAndFITSExposeMulti),

            new(
                Family: Strings.CodecVectorPreviews,
                OpenCount: SupportedImageFormats.VectorExtensions.Length,
                ExportCount: WritableCountIn(SupportedImageFormats.VectorExtensions),
                Animation: false,
                MultiPage: false,
                Metadata: true,
                Runtime: "Magick.NET",
                Notes: Strings.CodecSVGEMFWMFRasterizeAt),

            new(
                Family: Strings.MainUiDocumentPreviews,
                OpenCount: SupportedImageFormats.DocumentPreviewExtensions.Length,
                ExportCount: WritableCountIn(SupportedImageFormats.DocumentPreviewExtensions),
                Animation: false,
                MultiPage: true,
                Metadata: false,
                Runtime: status.GhostscriptAvailable
                    ? Strings.Format(nameof(Strings.CodecMagickNETGhostscriptFormat), status.GhostscriptSource)
                    : Strings.CodecMagickNETGhostscriptUnavailable,
                Notes: status.GhostscriptAvailable
                    ? Strings.CodecPDFEPSPSAIRasterized
                    : Strings.CodecInstallGhostscriptOrPlaceA),

            new(
                Family: Strings.CodecArchiveBooks,
                OpenCount: SupportedImageFormats.ArchiveExtensions.Length,
                ExportCount: 0,
                Animation: false,
                MultiPage: true,
                Metadata: false,
                Runtime: "System.IO.Compression + SharpCompress",
                Notes: Strings.CodecZIPCBZUseBuiltIn),

            new(
                Family: Strings.CodecCameraRAW,
                OpenCount: SupportedImageFormats.RawExtensions.Length,
                ExportCount: 0,
                Animation: false,
                MultiPage: null,
                Metadata: true,
                Runtime: Strings.CodecMagickNETLibrawEmbedded,
                Notes: Strings.CodecRAWFilesAreReadOnly),
        };

        return rows;
    }

    public static string BuildClipboardReport()
    {
        var status = CodecRuntime.Status;
        var provenance = BuildProvenance();
        var dependencyRows = BuildDependencyProvenanceRows(provenance, OcrCapabilityService.GetStatus());
        var writableExports = CountWritableExportFormats();
        var sb = new StringBuilder();

        sb.AppendLine("Images codec capability report");
        sb.AppendLine();
        sb.AppendLine("Runtime");
        sb.AppendLine($"- Application: {provenance.AppVersion}");
        sb.AppendLine($"- .NET runtime: {provenance.Runtime} ({provenance.ProcessArchitecture})");
        sb.AppendLine($"- Operating system: {provenance.OperatingSystem}");
        sb.AppendLine($"- App directory: {provenance.AppDirectory}");
        sb.AppendLine($"- Magick.NET: {provenance.MagickVersion} — {writableExports} writable export extensions active");
        if (provenance.MagickAssemblyPath is not null)
            sb.AppendLine($"- Magick.NET assembly: {provenance.MagickAssemblyPath}");
        sb.AppendLine($"- Magick security policy: {provenance.MagickPolicy.EnforcementText}");
        sb.AppendLine($"- Magick resource limits: {provenance.MagickPolicy.ResourceLimitSummary}");
        sb.AppendLine($"- Magick read policy: {provenance.MagickPolicy.ReadPolicySummary}");
        sb.AppendLine($"- Magick blocked write targets: {provenance.MagickPolicy.BlockedWriteSummary}");
        sb.AppendLine($"- Magick document delegates: {provenance.MagickPolicy.DocumentDelegateStatus}");
        sb.AppendLine($"- SharpCompress: {provenance.SharpCompressVersion} — archive book reader active");
        if (provenance.SharpCompressAssemblyPath is not null)
            sb.AppendLine($"- SharpCompress assembly: {provenance.SharpCompressAssemblyPath}");
        sb.AppendLine($"- Ghostscript: {(status.GhostscriptAvailable ? "available" : "not available")}");
        sb.AppendLine($"- Ghostscript source: {status.GhostscriptDirectory ?? status.GhostscriptSource}");
        if (provenance.GhostscriptRejection is not null)
            sb.AppendLine($"- Ghostscript passed over: {provenance.GhostscriptRejection}");
        if (provenance.GhostscriptVersion is not null)
            sb.AppendLine($"- Ghostscript version: {provenance.GhostscriptVersion}");
        if (provenance.GhostscriptDllPath is not null)
            sb.AppendLine($"- Ghostscript DLL: {provenance.GhostscriptDllPath}");
        if (provenance.GhostscriptDllSha256 is not null)
            sb.AppendLine($"- Ghostscript DLL SHA-256: {provenance.GhostscriptDllSha256}");
        sb.AppendLine($"- jpegtran: {(provenance.JpegTranAvailable ? "available" : "not available")}");
        sb.AppendLine($"- jpegtran source: {provenance.JpegTranExecutablePath ?? provenance.JpegTranSource}");
        if (provenance.JpegTranVersion is not null)
            sb.AppendLine($"- jpegtran version: {provenance.JpegTranVersion}");
        if (provenance.JpegTranSha256 is not null)
            sb.AppendLine($"- jpegtran SHA-256: {provenance.JpegTranSha256}");
        sb.AppendLine($"- c2patool: {(provenance.C2paToolAvailable ? "available" : "not available")}");
        sb.AppendLine($"- c2patool source: {provenance.C2paToolExecutablePath ?? provenance.C2paToolSource}");
        if (provenance.C2paToolVersion is not null)
            sb.AppendLine($"- c2patool version: {provenance.C2paToolVersion}");
        if (provenance.C2paToolSha256 is not null)
            sb.AppendLine($"- c2patool SHA-256: {provenance.C2paToolSha256}");
        foreach (var encoder in ExportEncoderRuntime.InspectAll(readVersions: false))
        {
            sb.AppendLine($"- {encoder.Pin.Name}: {encoder.StateText}");
            if (encoder.Sha256 is not null)
                sb.AppendLine($"- {encoder.Pin.Name} SHA-256: {encoder.Sha256}");
        }
        sb.AppendLine($"- JXL WIC codec: {(IsJxlWicAvailable() ? "installed (native decode preferred)" : "not installed (Magick.NET fallback)")}");
        sb.AppendLine($"- OS build: {provenance.OsBuild ?? "unknown"}");
        sb.AppendLine($"- WindowsCodecs.dll: {provenance.WindowsCodecsVersion?.ToString() ?? "unknown"}");
        foreach (var package in provenance.WindowsCodecPackages)
            sb.AppendLine($"- {package.DisplayName}: {package.Summary}");
        sb.AppendLine($"- Windows ML / ONNX Runtime: {GetOnnxRuntimeVersion()} ({OnnxRuntimeService.ProviderDetail})");
        sb.AppendLine();

        AppendDependencyProvenance(sb, dependencyRows);
        sb.AppendLine();

        sb.AppendLine("Capability matrix");
        foreach (var row in BuildCapabilityMatrix())
        {
            sb.AppendLine($"- {row.Family} — open: {row.OpenCount}, export: {row.ExportCount}, animation: {Tri(row.Animation)}, " +
                          $"multi-page: {Tri(row.MultiPage)}, metadata: {Tri(row.Metadata)}, runtime: {row.Runtime}");
            sb.AppendLine($"    {row.Notes}");
        }
        sb.AppendLine();

        AppendFamily(sb, "Common images", SupportedImageFormats.CommonExtensions);
        AppendFamily(sb, "Design and production", SupportedImageFormats.DesignExtensions);
        AppendFamily(sb, "Portable and scientific", SupportedImageFormats.PortableAndScientificExtensions);
        AppendFamily(sb, "Vector previews", SupportedImageFormats.VectorExtensions);
        AppendFamily(sb, "Document previews", SupportedImageFormats.DocumentPreviewExtensions);
        AppendFamily(sb, "Archive books", SupportedImageFormats.ArchiveExtensions);
        AppendFamily(sb, "Camera RAW", SupportedImageFormats.RawExtensions);
        AppendFamily(sb, "Export targets", ImageExportService.ExportExtensions);

        sb.AppendLine("Notes");
        sb.AppendLine("- PSD and PSB are handled in-process by Magick.NET.");
        sb.AppendLine("- Archive books are read-only; nested archives, document-preview entries, and unsafe paths are ignored.");
        sb.AppendLine("- PDF, EPS, PS, and AI preview rendering requires Ghostscript.");
        sb.AppendLine("- PDF, PDF/A, EPS, SVG, MVG/MSL, and URL-style write targets are blocked by the Magick.NET security policy.");
        sb.AppendLine("- Lossless JPEG writeback will require an approved libjpeg-turbo jpegtran.exe sidecar.");
        sb.AppendLine("- HEIC/HEIF is available as a read format in this Magick.NET build; export to AVIF, JXL, WebP, PNG, or TIFF.");
        sb.AppendLine("- Camera RAW formats are read-only preview formats; export through Save a copy.");

        return sb.ToString();
    }

    internal static void AppendDependencyProvenance(
        StringBuilder sb,
        IEnumerable<DependencyProvenanceRow> rows)
    {
        sb.AppendLine("Dependency provenance");
        foreach (var row in rows)
        {
            sb.AppendLine($"- {row.Name} [{row.Kind}]");
            sb.AppendLine($"    Source: {row.Source}");
            sb.AppendLine($"    Version: {row.Version}");
            sb.AppendLine($"    Path: {row.Path ?? "(not applicable)"}");
            sb.AppendLine($"    SHA-256: {row.Sha256 ?? "(not applicable)"}");
            sb.AppendLine($"    Advisory: {row.AdvisoryStatus}");
            sb.AppendLine($"    Action: {row.Action}");
        }
    }

    private static string Tri(bool? value) => value switch
    {
        true => "yes",
        false => "no",
        _ => "n/a"
    };

    private static int WritableCountIn(IEnumerable<string> extensions)
    {
        var count = 0;
        foreach (var ext in extensions.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var format = ImageExportService.TryResolveFormat(ext);
            if (format is null) continue;

            var info = MagickFormatInfo.Create(format.Value);
            if (info?.SupportsWriting == true) count++;
        }
        return count;
    }

    private static void AppendFamily(StringBuilder sb, string name, IEnumerable<string> extensions)
    {
        var items = extensions
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(e => e, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        sb.AppendLine($"{name} ({items.Length})");
        sb.AppendLine(string.Join(", ", items));
        sb.AppendLine();
    }

    private static int CountWritableExportFormats()
    {
        var count = 0;
        foreach (var ext in ImageExportService.ExportExtensions.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var format = ImageExportService.TryResolveFormat(ext);
            if (format is null) continue;

            var info = MagickFormatInfo.Create(format.Value);
            if (info?.SupportsWriting == true) count++;
        }

        return count;
    }

    private static string GetSharpCompressAssemblyVersion(string path)
    {
        // Diagnostics run in the viewer. Read the manifest without loading the archive parser.
        try
        {
            return AssemblyName.GetAssemblyName(path).Version?.ToString() ?? "unknown";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException)
        {
            return "unknown";
        }
    }

    private static string? TrySha256(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return null;

        try
        {
            using var stream = File.OpenRead(path);
            return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
        }
        catch
        {
            return null;
        }
    }

    private static bool IsVersionAtLeast(string value, int major, int minor, int patch)
    {
        var normalized = new string(value
            .TakeWhile(c => char.IsDigit(c) || c == '.')
            .ToArray());

        if (!Version.TryParse(normalized, out var version))
            return false;

        var required = new Version(major, minor, patch);
        return version >= required;
    }

    private static bool NativeRuntimeVersionsAreSupported(RuntimeProvenance provenance)
        => NativeRuntimeVersionService.IsImageMagickVersionSupported(provenance.ImageMagickVersion)
           && SqliteConnectionPolicy.IsRuntimeVersionSupported(provenance.SqliteRuntimeVersion);

    private static string GetOnnxRuntimeVersion()
    {
        try
        {
            var assembly = typeof(Microsoft.ML.OnnxRuntime.InferenceSession).Assembly;
            return assembly.GetName().Version?.ToString() ?? "unknown";
        }
        catch
        {
            return "unknown";
        }
    }

    internal static bool IsJxlWicAvailable()
    {
        try
        {
            // Minimal JPEG XL bare codestream header (2 bytes). If the WIC JXL codec extension
            // is installed (Windows 11 24H2+), BitmapDecoder.Create will succeed or at least not
            // throw NotSupportedException. An actual decode will fail on this truncated input, but
            // the codec discovery succeeds if the extension is registered.
            var jxlHeader = new byte[] { 0xFF, 0x0A };
            using var ms = new MemoryStream(jxlHeader, writable: false);
            BitmapDecoder.Create(ms, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None);
            return true;
        }
        catch (NotSupportedException) { return false; }
        catch (FileFormatException) { return true; } // codec found but rejected truncated input
        catch { return false; }
    }

    private static string? GetOnnxRuntimeAssemblyPath()
    {
        try
        {
            var location = typeof(Microsoft.ML.OnnxRuntime.InferenceSession).Assembly.Location;
            return string.IsNullOrWhiteSpace(location) ? null : location;
        }
        catch
        {
            return null;
        }
    }

    // Where the folder would be (the portable Data folder included), without creating it.
    private static string? BuildAppDataPath(params string[] relativeSegments)
        => AppStorage.PreferredAppDirectory() is { } root
            ? Path.Combine([root, .. relativeSegments])
            : null;
}
