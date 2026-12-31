using Images.Services;

namespace Images.Tests;

public sealed class CodecCapabilityServiceTests
{
    [Fact]
    public void WindowsCodecInventory_MarksARawExtensionBelowTheFixedRelease()
    {
        var versions = new Dictionary<string, Version>
        {
            ["Microsoft.RawImageExtension"] = new(2, 5, 41, 0),
            ["Microsoft.HEVCVideoExtensions"] = new(2, 4, 149, 0),
            ["Microsoft.WebpImageExtension"] = new(1, 2, 47, 0),
            ["Microsoft.JPEG-XLImageExtension"] = new(1, 2, 5, 0),
        };

        var packages = WindowsCodecInventory.Evaluate(name => versions.GetValueOrDefault(name));
        var advisory = WindowsCodecInventory.AdvisoryStatus(packages);

        var raw = Assert.Single(packages, package => package.DisplayName == "Raw Image Extension");
        Assert.True(raw.NeedsUpdate);
        Assert.Contains("Microsoft Store", raw.Summary, StringComparison.Ordinal);
        Assert.StartsWith("Update needed: Raw Image Extension 2.5.41.0 is older than 2.5.42.0", advisory, StringComparison.Ordinal);
        Assert.Equal("2.4.149.0", Assert.Single(packages, package => package.DisplayName == "HEVC Video Extensions").Summary);
        Assert.Equal("not installed", Assert.Single(packages, package => package.DisplayName == "AV1 Video Extension").Summary);
        Assert.Equal("1.2.5.0 (no reviewed floor)", Assert.Single(packages, package => package.DisplayName == "JPEG XL Image Extension").Summary);

        versions["Microsoft.RawImageExtension"] = new(2, 5, 42, 0);
        var current = WindowsCodecInventory.AdvisoryStatus(WindowsCodecInventory.Evaluate(name => versions.GetValueOrDefault(name)));
        Assert.StartsWith("OK:", current, StringComparison.Ordinal);
        Assert.Contains("No floor is reviewed for AV1 Video Extension or JPEG XL Image Extension", current, StringComparison.Ordinal);
    }

    [Theory]
    // Windows 10 stays on the 2.4 branch of the Raw extension, Windows 11 gets 2.5.
    [InlineData("Microsoft.RawImageExtension", "2.4.42.0", true)]
    [InlineData("Microsoft.RawImageExtension", "2.4.43.0", false)]
    [InlineData("Microsoft.RawImageExtension", "2.5.41.0", true)]
    [InlineData("Microsoft.RawImageExtension", "2.5.42.0", false)]
    [InlineData("Microsoft.HEIFImageExtension", "1.2.61.0", true)]
    [InlineData("Microsoft.HEIFImageExtension", "1.2.62.0", false)]
    [InlineData("Microsoft.WebpImageExtension", "1.2.30.0", true)]
    [InlineData("Microsoft.WebpImageExtension", "1.2.31.0", false)]
    // The Store's HEVC package and the device maker's are fixed at different numbers.
    [InlineData("Microsoft.HEVCVideoExtension", "2.4.150.0", true)]
    [InlineData("Microsoft.HEVCVideoExtensions", "2.4.149.0", false)]
    [InlineData("Microsoft.HEVCVideoExtensions", "2.2.9.0", true)]
    [InlineData("Microsoft.AV1VideoExtension", "1.0.0.0", false)]
    public void WindowsCodecInventory_UsesTheFloorOfTheInstalledBranch(string package, string installed, bool needsUpdate)
    {
        var packages = WindowsCodecInventory.Evaluate(name => name == package ? Version.Parse(installed) : null);

        Assert.Equal(needsUpdate, Assert.Single(packages, item => item.Installed is not null).NeedsUpdate);
    }

    [Fact]
    public void WindowsCodecInventory_SaysWhichMonthOfWindowsFixesIsMissing()
    {
        Assert.Null(WindowsCodecInventory.MissingWindowsFixes("26100.10185"));
        Assert.Null(WindowsCodecInventory.MissingWindowsFixes("22621.5768"));

        var missing = WindowsCodecInventory.MissingWindowsFixes("19045.7939");
        Assert.NotNull(missing);
        Assert.Contains("2026", missing, StringComparison.Ordinal);
        Assert.StartsWith("Update needed: " + missing, WindowsCodecInventory.AdvisoryStatus([], "19045.7939"), StringComparison.Ordinal);
    }

    [Fact]
    public void SystemInfo_ListsTheOsBuildAndEveryStoreCodecExtension()
    {
        var info = CliReport.BuildSystemInfo();

        Assert.Contains("- OS build:", info, StringComparison.Ordinal);
        Assert.Contains("- WindowsCodecs.dll:", info, StringComparison.Ordinal);
        foreach (var (displayName, _, _) in WindowsCodecInventory.Known)
            Assert.Contains($"- {displayName}:", info, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildDependencyProvenanceRows_IncludesRuntimeNuGetAndModelStatus()
    {
        var rows = CodecCapabilityService.BuildDependencyProvenanceRows(
            ReadyProvenance(),
            new OcrCapabilityService.OcrCapabilityStatus(
                IsAvailable: false,
                LanguageCount: 0,
                LanguageSummary: "No Windows OCR languages installed",
                StatusTitle: "OCR needs setup",
                StatusDetail: "Install a Windows language pack with OCR support.",
                BadgeText: "Setup needed"));

        Assert.Contains(rows, row =>
            row.Name == ".NET Desktop Runtime"
            && row.Kind == "Runtime"
            && row.Source.Contains("dotnet.microsoft.com", StringComparison.Ordinal));

        Assert.Contains(rows, row =>
            row.Name.StartsWith("Magick.NET", StringComparison.Ordinal)
            && row.Kind == "NuGet"
            && row.Source.Contains("nuget.org/packages/Magick.NET-Q16-HDRI-AnyCPU", StringComparison.Ordinal)
            && row.AdvisoryStatus.Contains("14.11.0", StringComparison.Ordinal));

        Assert.Contains(rows, row =>
            row.Name == "Magick.NET security policy"
            && row.Kind == "Policy"
            && row.AdvisoryStatus.Contains("Resource limits", StringComparison.Ordinal)
            && row.Action.Contains(".pdf", StringComparison.Ordinal));

        Assert.Contains(rows, row =>
            row.Name == "Native ImageMagick / SQLite"
            && row.Kind == "Native runtime"
            && row.Version.Contains("ImageMagick 7.1.2-27", StringComparison.Ordinal)
            && row.Version.Contains("SQLite 3.55.0", StringComparison.Ordinal)
            && row.AdvisoryStatus.StartsWith("OK:", StringComparison.Ordinal));

        Assert.Contains(rows, row =>
            row.Name == "SharpCompress"
            && row.Kind == "NuGet"
            && row.AdvisoryStatus.StartsWith("OK: 0.51.0+", StringComparison.Ordinal)
            && row.AdvisoryStatus.Contains("GHSA-9wqh-c734-p5x8", StringComparison.Ordinal)
            && row.Action.Contains("0.51.0+", StringComparison.Ordinal));

        Assert.Contains(rows, row =>
            row.Name == "Windows.Media.Ocr"
            && row.Kind == "OS runtime"
            && row.Action.Contains("Install a Windows OCR language capability", StringComparison.Ordinal));

        Assert.Contains(rows, row =>
            row.Name == "Local model registry"
            && row.Kind == "Model"
            && row.AdvisoryStatus.Contains("SHA-256 matched", StringComparison.Ordinal)
            && row.Action.Contains("Model Manager", StringComparison.Ordinal));
    }

    [Fact]
    public void BuildClipboardReport_IncludesDependencyProvenanceActions()
    {
        var report = CodecCapabilityService.BuildClipboardReport();

        Assert.Contains("Dependency provenance", report, StringComparison.Ordinal);
        Assert.Contains("Advisory:", report, StringComparison.Ordinal);
        Assert.Contains("Action:", report, StringComparison.Ordinal);
        Assert.Contains("Local model registry", report, StringComparison.Ordinal);
        Assert.Contains("SharpCompress", report, StringComparison.Ordinal);
        Assert.Contains("Magick security policy", report, StringComparison.Ordinal);
        Assert.Contains("Magick blocked write targets", report, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildClipboardReport_ListsEveryExportEncoder()
    {
        var report = CodecCapabilityService.BuildClipboardReport();

        foreach (var pin in ExportEncoderRuntime.Pins)
            Assert.Matches($@"(?m)^- {pin.Name}: (available for {pin.Format} export|not staged; {pin.Format} export uses Magick\.NET)\r?$", report);
    }

    private static CodecCapabilityService.RuntimeProvenance ReadyProvenance()
        => new(
            AppVersion: "Images 0.2.15",
            Runtime: ".NET 9.0.15",
            OperatingSystem: "Windows",
            ProcessArchitecture: "X64",
            AppDirectory: @"C:\Images",
            MagickVersion: "14.13.0",
            MagickNetRuntimeVersion: "Magick.NET 14.13.0",
            ImageMagickVersion: "ImageMagick 7.1.2-27",
            SqliteRuntimeVersion: "3.55.0",
            MagickAssemblyPath: null,
            MagickPolicy: MagickSecurityPolicy.Configure(true, "test Ghostscript"),
            SharpCompressVersion: "0.48.1.0",
            SharpCompressAssemblyPath: null,
            GhostscriptAvailable: true,
            GhostscriptDirectory: @"C:\Images\Codecs\Ghostscript",
            GhostscriptSource: "app-local Codecs\\Ghostscript",
            GhostscriptVersion: "10.08.1",
            GhostscriptDllPath: null,
            GhostscriptDllSha256: "sha256:ghostscript-test",
            JpegTranAvailable: false,
            JpegTranExecutablePath: null,
            JpegTranSource: "Not found",
            JpegTranVersion: null,
            JpegTranSha256: null,
            JpegTranStatus: "jpegtran not available",
            C2paToolAvailable: false,
            C2paToolExecutablePath: null,
            C2paToolSource: "Not found",
            C2paToolVersion: null,
            C2paToolSha256: null,
            C2paToolStatus: "c2patool not available");
}
