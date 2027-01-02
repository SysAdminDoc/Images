using Images.Services;

namespace Images.Tests;

public sealed class WicJpegSecurityPolicyTests
{
    [Theory]
    [InlineData(10, 0, 19041, 6215, false)]
    [InlineData(10, 0, 19041, 6216, true)]
    [InlineData(10, 0, 20348, 3988, false)]
    [InlineData(10, 0, 20348, 3989, true)]
    [InlineData(10, 0, 22621, 5767, false)]
    [InlineData(10, 0, 22631, 5768, true)]
    [InlineData(10, 0, 26100, 4945, false)]
    [InlineData(10, 0, 26100, 4946, true)]
    [InlineData(10, 0, 26200, 1, true)]
    public void IsPatched_UsesBranchSpecificAugust2025Floors(
        int major,
        int minor,
        int build,
        int revision,
        bool expected)
    {
        Assert.Equal(expected, WicJpegSecurityPolicy.IsPatched(new Version(major, minor, build, revision)));
    }

    [Fact]
    public void ShouldBypassWic_UnknownVersionOnlyBlocksJpegFamily()
    {
        var unknown = WicJpegSecurityPolicy.Evaluate(null, "probe failed");

        Assert.True(WicJpegSecurityPolicy.ShouldBypassWic("photo.jpeg", unknown));
        Assert.True(WicJpegSecurityPolicy.ShouldBypassWic(".jfif", unknown));
        Assert.False(WicJpegSecurityPolicy.ShouldBypassWic("photo.png", unknown));
    }

    [Fact]
    public void ShouldBypassWic_BelowTheNewestWicFix_LeavesOnlyJpegXrToWic()
    {
        var behind = WicJpegSecurityPolicy.Evaluate(new Version(10, 0, 26100, 10000), osBuild: "26100.10000");
        var unlisted = WicJpegSecurityPolicy.Evaluate(new Version(10, 0, 26100, 10000), osBuild: "99999.1");

        Assert.True(behind.MissingWicFix);
        Assert.True(WicJpegSecurityPolicy.ShouldBypassWic("photo.png", behind));
        Assert.True(WicJpegSecurityPolicy.ShouldBypassWic(".tiff", behind));
        Assert.False(WicJpegSecurityPolicy.ShouldBypassWic("photo.jxr", behind));
        Assert.False(unlisted.MissingWicFix);
        Assert.False(WicJpegSecurityPolicy.ShouldBypassWic("photo.png", unlisted));
    }

    [Theory]
    [InlineData("19044.7939", false, true)]
    [InlineData("19044.7940", false, false)]
    [InlineData("20348.6015", true, true)]
    [InlineData("20348.6016", true, false)]
    [InlineData("26100.33916", true, true)]
    [InlineData("26100.33917", true, false)]
    [InlineData("26100.33916", false, false)]
    [InlineData("26100.10185", false, false)]
    [InlineData("26100.10184", false, true)]
    public void LacksNewestFix_JudgesLtscAndServerBuilds(string osBuild, bool server, bool missing)
    {
        Assert.Equal(missing, WicJpegSecurityPolicy.Evaluate(new Version(10, 0, 26100, 10000), osBuild: osBuild, server: server).MissingWicFix);
    }

    [Fact]
    public void EveryBuildTheInstallerAccepts_HasAFixEntry_AndTheAdvisoryNamesTheCves()
    {
        // Windows 10 and 11 client builds and Windows Server builds from the installer's
        // MinVersion (10.0.17763) up.
        int[] client = [17763, 18362, 18363, 19041, 19042, 19043, 19044, 19045, 22000, 22621, 22631, 26100, 26200, 26300, 28000];
        int[] server = [17763, 18362, 18363, 19041, 19042, 20348, 25398, 26100];

        Assert.Empty(client.Concat(server).Where(build => !WindowsCodecInventory.WindowsCodecFixes.ContainsKey(build)));

        var advisory = WindowsCodecInventory.MissingWindowsFixes("26100.33916", server: true);
        Assert.NotNull(advisory);
        foreach (var cve in new[] { "CVE-2026-126515", "CVE-2026-125499", "CVE-2026-122573", "CVE-2026-122205", "CVE-2026-125497" })
            Assert.Contains(cve, advisory, StringComparison.Ordinal);
    }
}
