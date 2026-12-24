using Images.Services;

namespace Images.Tests;

public sealed class NativeRuntimeVersionServiceTests
{
    [Theory]
    [InlineData("libwebp 1.6.0 [0210]", "1.6.0", true)]
    [InlineData("LIBTIFF, Version 4.7.2", "4.7.2", true)]
    [InlineData("0.22.3-Release", "0.22.3", true)]
    [InlineData("1.23.6", "1.23.7", false)]
    [InlineData("libpng 1.6.9", "1.6.59", false)]
    [InlineData("unknown", "1.0.0", false)]
    public void IsLibraryVersionAtLeast_ComparesTheNumberInTheCoderText(string reported, string minimum, bool expected)
        => Assert.Equal(expected, NativeRuntimeVersionService.IsLibraryVersionAtLeast(reported, minimum));

    [Fact]
    public void LoadedDecoders_AreAtOrAboveTheirFloors()
    {
        var decoders = NativeRuntimeVersionService.Decoders;

        Assert.Equal(NativeRuntimeVersionService.DecoderFloors.Count, decoders.Count);
        Assert.All(decoders, decoder => Assert.True(decoder.Supported, $"{decoder.Library} {decoder.Reported} is below {decoder.Minimum}"));
        Assert.Equal(
            "OK: every decoder is at or above its reviewed floor.",
            CodecCapabilityService.DecoderAdvisoryStatus(decoders));
    }

    [Theory]
    [InlineData("ImageMagick 7.1.2-27 Q16-HDRI x64", true)]
    [InlineData("7.1.2-2", true)]
    [InlineData("7.1.2-1", false)]
    [InlineData("7.1.1-99", false)]
    [InlineData("unknown", false)]
    [InlineData(null, false)]
    public void IsImageMagickVersionSupported_EnforcesReviewedFloor(string? value, bool expected)
        => Assert.Equal(expected, NativeRuntimeVersionService.IsImageMagickVersionSupported(value));

    [Fact]
    public void Current_ReportsLoadedMagickNetImageMagickAndSqliteVersions()
    {
        var versions = NativeRuntimeVersionService.Current;

        Assert.NotEqual("unknown", versions.MagickNetVersion);
        Assert.NotEqual("unknown", versions.ImageMagickVersion);
        Assert.NotEqual("unknown", versions.SqliteVersion);
        Assert.True(versions.ImageMagickSupported, versions.ImageMagickVersion);
        Assert.True(versions.SqliteSupported, versions.SqliteVersion);
    }

    [Fact]
    public void BuildStartupWarnings_ReportsEachUnsupportedNativeRuntime()
    {
        var warnings = NativeRuntimeVersionService.BuildStartupWarnings(
            new NativeRuntimeVersions("14.15.0", "7.1.2-1", "3.49.0"));

        Assert.Equal(2, warnings.Count);
        Assert.Contains(warnings, warning => warning.Contains("ImageMagick", StringComparison.Ordinal));
        Assert.Contains(warnings, warning => warning.Contains("SQLite", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("10.08.1", 10, 8, 1)]
    [InlineData("gs10.08.1", 10, 8, 1)]
    [InlineData("GS9.56.1", 9, 56, 1)]
    [InlineData("gs9.26", 9, 26, 0)]
    [InlineData("10.10.0", 10, 10, 0)]
    public void TryParseGhostscriptVersion_ReadsReleaseAndFolderNames(string value, int major, int minor, int patch)
    {
        Assert.True(NativeRuntimeVersionService.TryParseGhostscriptVersion(value, out var version));
        Assert.Equal(new Version(major, minor, patch), version);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("bin")]
    [InlineData("gs")]
    [InlineData("ghostscript-10.08.1-backup")]
    public void TryParseGhostscriptVersion_RejectsNamesThatAreNotAVersion(string? value)
    {
        Assert.False(NativeRuntimeVersionService.TryParseGhostscriptVersion(value, out _));
    }

    [Fact]
    public void GhostscriptFloor_IsTheReviewedReleaseAndComparesByNumber()
    {
        Assert.Equal("10.08.1", NativeRuntimeVersionService.MinimumGhostscriptVersion);
        Assert.True(NativeRuntimeVersionService.TryParseGhostscriptVersion(
            NativeRuntimeVersionService.MinimumGhostscriptVersion, out var floor));

        Assert.True(NativeRuntimeVersionService.IsGhostscriptVersionSupported(floor));
        Assert.True(NativeRuntimeVersionService.IsGhostscriptVersionSupported(new Version(10, 10, 0)));
        Assert.True(NativeRuntimeVersionService.IsGhostscriptVersionSupported(new Version(11, 0, 0)));
        Assert.False(NativeRuntimeVersionService.IsGhostscriptVersionSupported(new Version(10, 8, 0)));
        Assert.False(NativeRuntimeVersionService.IsGhostscriptVersionSupported(new Version(9, 56, 1)));
        Assert.False(NativeRuntimeVersionService.IsGhostscriptVersionSupported(null));
        Assert.Equal("10.08.1", NativeRuntimeVersionService.FormatGhostscriptVersion(floor));
    }
}
