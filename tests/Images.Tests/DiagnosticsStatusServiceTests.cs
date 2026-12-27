using Images.Services;

namespace Images.Tests;

public sealed class DiagnosticsStatusServiceTests
{
    [Fact]
    public void BuildStatusItems_WhenRuntimesReady_ReturnsCoreDiagnostics()
    {
        var items = DiagnosticsStatusService.BuildStatusItems(
            ReadyProvenance(),
            new OcrCapabilityService.OcrCapabilityStatus(
                IsAvailable: true,
                LanguageCount: 1,
                LanguageSummary: "English (United States) (en-US)",
                StatusTitle: "Text extraction ready",
                StatusDetail: "OCR runs locally.",
                BadgeText: "Ready"),
            updateChecksEnabled: true,
            lastUpdateCheckUtc: new DateTime(2026, 5, 5, 14, 0, 0, DateTimeKind.Utc),
            appDataRoot: @"C:\Users\test\AppData\Local\Images",
            logsPath: AppContext.BaseDirectory,
            thumbnailsPath: @"C:\Users\test\AppData\Local\Images\thumbs",
            crashLogPath: @"C:\Users\test\AppData\Local\Images\crash.log",
            thumbnailCache: new ThumbnailCacheHealth(
                IsAvailable: true,
                Root: @"C:\Users\test\AppData\Local\Images\thumbs",
                Bytes: 2 * 1024 * 1024,
                FileCount: 42,
                TempFileCount: 1,
                CapBytes: 512L * 1024 * 1024,
                LastEvictionSweepUtc: new DateTime(2026, 5, 5, 13, 0, 0, DateTimeKind.Utc)));

        Assert.Contains(items, item => item.Title == "Text extraction" && item.Tone == DiagnosticsStatusService.ReadyTone);
        Assert.Contains(items, item => item.Title == "Document previews" && item.Status == "Ghostscript ready");
        Assert.Contains(items, item => item.Title == "Image codecs" && item.Detail.Contains("14.13.0", StringComparison.Ordinal));
        Assert.Contains(items, item =>
            item.Title == "Native dependencies"
            && item.Status == "Reviewed versions active"
            && item.Tone == DiagnosticsStatusService.ReadyTone
            && item.Detail.Contains("ImageMagick 7.1.2-27", StringComparison.Ordinal)
            && item.Detail.Contains("SQLite 3.55.0", StringComparison.Ordinal));
        Assert.Contains(items, item => item.Title == "Content credentials" && item.Status == "c2patool ready" && item.Tone == DiagnosticsStatusService.ReadyTone);
        Assert.Contains(items, item => item.Title == "Logs" && item.Tone == DiagnosticsStatusService.ReadyTone);
        Assert.Contains(items, item => item.Title == "Storage" && item.Status == "Writable storage ready");
        Assert.Contains(items, item => item.Title == "Thumbnail cache" && item.Status == "Thumbnail cache ready" && item.Detail.Contains("42 files", StringComparison.Ordinal));
        Assert.Contains(items, item => item.Title == "Update checks" && item.Detail.StartsWith("Last successful check:", StringComparison.Ordinal));
        Assert.Contains(items, item => item.Title == "Background work" && item.Status == "Background work idle");
    }

    [Fact]
    public void BuildStatusItems_WhenOptionalCapabilitiesMissing_FlagsActionableWarnings()
    {
        var items = DiagnosticsStatusService.BuildStatusItems(
            ReadyProvenance() with
            {
                GhostscriptAvailable = false,
                GhostscriptDirectory = null,
                GhostscriptVersion = null,
                GhostscriptDllPath = null,
                GhostscriptDllSha256 = null,
                C2paToolAvailable = false,
                C2paToolExecutablePath = null,
                C2paToolSource = "Not found",
                C2paToolVersion = null,
                C2paToolSha256 = null,
                C2paToolStatus = "c2patool not found"
            },
            new OcrCapabilityService.OcrCapabilityStatus(
                IsAvailable: false,
                LanguageCount: 0,
                LanguageSummary: "No Windows OCR languages installed",
                StatusTitle: "OCR needs setup",
                StatusDetail: "Install a Windows language pack with OCR support.",
                BadgeText: "Setup needed"),
            updateChecksEnabled: false,
            lastUpdateCheckUtc: null,
            appDataRoot: null,
            logsPath: null,
            thumbnailsPath: null,
            crashLogPath: @"C:\Temp\Images\crash.log");

        Assert.Contains(items, item => item.Title == "Text extraction" && item.Tone == DiagnosticsStatusService.WarningTone);
        Assert.Contains(items, item => item.Title == "Document previews" && item.Tone == DiagnosticsStatusService.WarningTone);
        Assert.Contains(items, item => item.Title == "Content credentials" && item.Tone == DiagnosticsStatusService.WarningTone && item.Detail.Contains("degraded", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(items, item => item.Title == "Storage" && item.Tone == DiagnosticsStatusService.WarningTone);
        Assert.Contains(items, item => item.Title == "Update checks" && item.Tone == DiagnosticsStatusService.InfoTone);
    }

    [Fact]
    public void BuildStatusItems_WhenNativeRuntimeIsBelowFloor_FlagsWarning()
    {
        var items = DiagnosticsStatusService.BuildStatusItems(
            ReadyProvenance() with { ImageMagickVersion = "ImageMagick 7.1.2-1", SqliteRuntimeVersion = "3.49.0" },
            new OcrCapabilityService.OcrCapabilityStatus(
                IsAvailable: true,
                LanguageCount: 1,
                LanguageSummary: "English (United States) (en-US)",
                StatusTitle: "Text extraction ready",
                StatusDetail: "OCR runs locally.",
                BadgeText: "Ready"),
            updateChecksEnabled: false,
            lastUpdateCheckUtc: null,
            appDataRoot: @"C:\Users\test\AppData\Local\Images",
            logsPath: AppContext.BaseDirectory,
            thumbnailsPath: @"C:\Users\test\AppData\Local\Images\thumbs",
            crashLogPath: @"C:\Users\test\AppData\Local\Images\crash.log");

        Assert.Contains(items, item =>
            item.Title == "Native dependencies"
            && item.Status == "Native version needs attention"
            && item.Tone == DiagnosticsStatusService.WarningTone
            && item.Detail.Contains("minimum ImageMagick 7.1.2-2", StringComparison.Ordinal)
            && item.Detail.Contains("minimum 3.55.0", StringComparison.Ordinal));
    }

    // V140-299: the release gate wants SQLite 3.55.0, so an older one fails the check here too.
    [Fact]
    public void BuildStatusItems_WhenOnlySqliteIsOlderThanTheReleaseFloor_FlagsWarning()
    {
        var items = DiagnosticsStatusService.BuildStatusItems(
            ReadyProvenance() with { SqliteRuntimeVersion = "3.54.9" },
            new OcrCapabilityService.OcrCapabilityStatus(
                IsAvailable: true,
                LanguageCount: 1,
                LanguageSummary: "English (United States) (en-US)",
                StatusTitle: "Text extraction ready",
                StatusDetail: "OCR runs locally.",
                BadgeText: "Ready"),
            updateChecksEnabled: false,
            lastUpdateCheckUtc: null,
            appDataRoot: @"C:\Users\test\AppData\Local\Images",
            logsPath: AppContext.BaseDirectory,
            thumbnailsPath: @"C:\Users\test\AppData\Local\Images\thumbs",
            crashLogPath: @"C:\Users\test\AppData\Local\Images\crash.log");

        Assert.Contains(items, item =>
            item.Title == "Native dependencies"
            && item.Status == "Native version needs attention"
            && item.Tone == DiagnosticsStatusService.WarningTone
            && item.Detail.Contains("SQLite 3.54.9", StringComparison.Ordinal)
            && item.Detail.Contains("minimum 3.55.0", StringComparison.Ordinal));
    }

    [Fact]
    public void BuildStatusItems_WhenBackgroundWorkHasFailures_FlagsWarning()
    {
        var items = DiagnosticsStatusService.BuildStatusItems(
            ReadyProvenance(),
            new OcrCapabilityService.OcrCapabilityStatus(
                IsAvailable: true,
                LanguageCount: 1,
                LanguageSummary: "English (United States) (en-US)",
                StatusTitle: "Text extraction ready",
                StatusDetail: "OCR runs locally.",
                BadgeText: "Ready"),
            updateChecksEnabled: false,
            lastUpdateCheckUtc: null,
            appDataRoot: @"C:\Users\test\AppData\Local\Images",
            logsPath: AppContext.BaseDirectory,
            thumbnailsPath: @"C:\Users\test\AppData\Local\Images\thumbs",
            crashLogPath: @"C:\Users\test\AppData\Local\Images\crash.log",
            backgroundTasks: new BackgroundTaskSnapshot(
                Started: 3,
                Running: 0,
                Completed: 1,
                Faulted: 2,
                Canceled: 0));

        Assert.Contains(items, item =>
            item.Title == "Background work"
            && item.Status == "Background work needs attention"
            && item.Tone == DiagnosticsStatusService.WarningTone
            && item.Detail.Contains("2 failed", StringComparison.Ordinal));
    }

    [Fact]
    public void BuildStatusItems_WithLegacyMonitorProfile_ReportsEffectiveDestination()
    {
        var display = DisplayColorService.CreateStateForTest(
            @"\\.\DISPLAY2",
            advancedColorKnown: true,
            advancedColorEnabled: false,
            profilePath: @"C:\Color\WideGamut.icc",
            profileData: ImageMagick.ColorProfiles.AppleRGB.ToByteArray(),
            bitsPerColorChannel: 8);

        var items = DiagnosticsStatusService.BuildStatusItems(
            ReadyProvenance(),
            new OcrCapabilityService.OcrCapabilityStatus(
                IsAvailable: true,
                LanguageCount: 1,
                LanguageSummary: "English (United States) (en-US)",
                StatusTitle: "Text extraction ready",
                StatusDetail: "OCR runs locally.",
                BadgeText: "Ready"),
            updateChecksEnabled: false,
            lastUpdateCheckUtc: null,
            appDataRoot: @"C:\Users\test\AppData\Local\Images",
            logsPath: AppContext.BaseDirectory,
            thumbnailsPath: @"C:\Users\test\AppData\Local\Images\thumbs",
            crashLogPath: @"C:\Users\test\AppData\Local\Images\crash.log",
            displayColor: display,
            colorManagementEnabled: true);

        Assert.Contains(items, item =>
            item.Title == "Display color"
            && item.Status == "Monitor ICC active"
            && item.Detail.Contains("WideGamut.icc", StringComparison.Ordinal)
            && item.Detail.Contains(@"\\.\DISPLAY2", StringComparison.Ordinal));
    }

    [Fact]
    public void BuildStatusItems_WithHdrOutput_ReportsColorSpaceAndLuminance()
    {
        var display = DisplayColorService.CreateStateForTest(
            @"\\.\DISPLAY1",
            advancedColorKnown: true,
            advancedColorEnabled: true,
            profilePath: null,
            profileData: null,
            bitsPerColorChannel: 10,
            hdrCapabilitiesKnown: true,
            hdrActive: true,
            hdrColorSpace: "RGB PQ (BT.2020)",
            hdrBitsPerColor: 10,
            hdrMinLuminance: 0.005f,
            hdrMaxLuminance: 1000,
            hdrMaxFullFrameLuminance: 600);

        var items = DiagnosticsStatusService.BuildStatusItems(
            ReadyProvenance(),
            new OcrCapabilityService.OcrCapabilityStatus(
                IsAvailable: true,
                LanguageCount: 1,
                LanguageSummary: "English (United States) (en-US)",
                StatusTitle: "Text extraction ready",
                StatusDetail: "OCR runs locally.",
                BadgeText: "Ready"),
            updateChecksEnabled: false,
            lastUpdateCheckUtc: null,
            appDataRoot: @"C:\Users\test\AppData\Local\Images",
            logsPath: AppContext.BaseDirectory,
            thumbnailsPath: @"C:\Users\test\AppData\Local\Images\thumbs",
            crashLogPath: @"C:\Users\test\AppData\Local\Images\crash.log",
            displayColor: display,
            colorManagementEnabled: true);

        Assert.Contains(items, item =>
            item.Title == "Display color"
            && item.Detail.Contains("RGB PQ (BT.2020)", StringComparison.Ordinal)
            && item.Detail.Contains("peak 1000 nits", StringComparison.Ordinal)
            && item.Detail.Contains("full-frame 600 nits", StringComparison.Ordinal));
    }

    private static CodecCapabilityService.RuntimeProvenance ReadyProvenance()
        => new(
            AppVersion: "Images 0.2.9",
            Runtime: ".NET 9.0.15",
            OperatingSystem: "Windows",
            ProcessArchitecture: "X64",
            AppDirectory: @"C:\Images",
            MagickVersion: "14.13.0",
            MagickNetRuntimeVersion: "Magick.NET 14.13.0",
            ImageMagickVersion: "ImageMagick 7.1.2-27",
            SqliteRuntimeVersion: "3.55.0",
            MagickAssemblyPath: @"C:\Images\Magick.NET-Q16-HDRI-AnyCPU.dll",
            // Built, not configured: the process keeps the first delegate policy it set, which has
            // Ghostscript previews only where Ghostscript is staged.
            MagickPolicy: MagickSecurityPolicy.CreateReport(
                policyInitialized: true,
                documentDelegatesEnabled: true,
                documentDelegateSource: "installed Ghostscript"),
            SharpCompressVersion: "0.47.4.0",
            SharpCompressAssemblyPath: @"C:\Images\SharpCompress.dll",
            GhostscriptAvailable: true,
            GhostscriptDirectory: @"C:\Program Files\gs\gs10.04.0\bin",
            GhostscriptSource: "installed Ghostscript",
            GhostscriptVersion: "10.04.0",
            GhostscriptDllPath: @"C:\Program Files\gs\gs10.04.0\bin\gsdll64.dll",
            GhostscriptDllSha256: "sha256:test",
            JpegTranAvailable: true,
            JpegTranExecutablePath: @"C:\Images\Codecs\JpegTran\jpegtran.exe",
            JpegTranSource: "app-local Codecs\\JpegTran",
            JpegTranVersion: "libjpeg-turbo 3.1.4.1",
            JpegTranSha256: "sha256:jpegtran-test",
            JpegTranStatus: "jpegtran available via app-local Codecs\\JpegTran",
            C2paToolAvailable: true,
            C2paToolExecutablePath: @"C:\Images\Codecs\C2paTool\c2patool.exe",
            C2paToolSource: "app-local Codecs\\C2paTool",
            C2paToolVersion: "c2patool 0.38.0",
            C2paToolSha256: "sha256:c2pa-test",
            C2paToolStatus: "c2patool available via app-local Codecs\\C2paTool");
}
