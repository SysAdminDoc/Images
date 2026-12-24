using System.IO;
using Images.Services;

namespace Images.Tests;

public sealed class LaunchModeTests
{
    [Fact]
    public void TryResolvePeekArgs_AcceptsExactTwoTokenPeekLaunch()
    {
        using var temp = TestDirectory.Create();
        var image = temp.WriteFile("photo.jpg");

        var resolved = Images.App.TryResolvePeekArgs(["--peek", image], out var path);

        Assert.True(resolved);
        Assert.Equal(Path.GetFullPath(image), path);
    }

    [Theory]
    [InlineData()]
    [InlineData("--peek")]
    [InlineData("--peek", "missing.jpg")]
    [InlineData("--peek", "missing.jpg", "--extra")]
    [InlineData("--PEEK", @"\\?\C:\temp\photo.jpg")]
    public void TryResolvePeekArgs_RejectsAmbiguousOrUnsafeLaunches(params string[] args)
    {
        var resolved = Images.App.TryResolvePeekArgs(args, out var path);

        Assert.False(resolved);
        Assert.Equal(string.Empty, path);
    }

    [Theory]
    [InlineData("--uia-background")]
    [InlineData("--UIA-BACKGROUND", "photo.jpg")]
    public void IsUiaBackgroundLaunch_AcceptsExactFlagAnywhere(params string[] args)
    {
        Assert.True(Images.App.IsUiaBackgroundLaunch(args));
    }

    [Theory]
    [InlineData()]
    [InlineData("--uia-background-extra")]
    [InlineData("photo.jpg")]
    public void IsUiaBackgroundLaunch_RejectsMissingOrPrefixOnlyFlag(params string[] args)
    {
        Assert.False(Images.App.IsUiaBackgroundLaunch(args));
    }

    [Fact]
    public void LaunchTimingSnapshot_ClampsNegativeProcessElapsed()
    {
        var snapshot = LaunchTiming.CreateSnapshot(
            "test",
            processStartedAt: new DateTimeOffset(2026, 5, 5, 12, 0, 1, TimeSpan.Zero),
            appElapsed: TimeSpan.FromMilliseconds(42),
            now: new DateTimeOffset(2026, 5, 5, 12, 0, 0, TimeSpan.Zero),
            detail: "  ");

        Assert.Equal("test", snapshot.Milestone);
        Assert.Equal(0, snapshot.ProcessElapsedMs);
        Assert.Equal(42, snapshot.AppElapsedMs);
        Assert.Null(snapshot.Detail);
    }

    [Fact]
    public void HelpText_ExplainsListenModeSessionToken()
    {
        var help = CliReport.BuildHelpText();

        Assert.Contains("session token as the first line", help, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("tcp://127.0.0.1:<port>", help, StringComparison.Ordinal);
    }

    [Fact]
    public void AppDomainHandler_SkipsACrashTheDispatcherAlreadyReported()
    {
        var reported = new InvalidOperationException("boom");

        Assert.False(Images.App.ShouldReportAppDomainException(reported, reported));
        Assert.False(Images.App.ShouldReportAppDomainException(new System.Reflection.TargetInvocationException(reported), reported));
        Assert.True(Images.App.ShouldReportAppDomainException(new InvalidOperationException("other"), reported));
        Assert.True(Images.App.ShouldReportAppDomainException(reported, null));
    }

    [Fact]
    public void MissingNativeFileName_FindsTheDllInTheExceptionChain()
    {
        var failure = new TypeInitializationException(
            "ImageMagick.Environment",
            new DllNotFoundException("Unable to load DLL 'Magick.Native-Q16-HDRI-x64.dll' or one of its dependencies."));

        Assert.Equal("Magick.Native-Q16-HDRI-x64.dll", Images.App.MissingNativeFileName(failure));
        Assert.Null(Images.App.MissingNativeFileName(new InvalidOperationException("no file here")));
    }

    [Fact]
    public void ReportDispatcherUnhandledException_ReturnsUnhandledAfterReportingCrash()
    {
        var exception = new InvalidOperationException("boom");
        var calls = new List<string>();

        var handled = Images.App.ReportDispatcherUnhandledException(
            exception,
            ex =>
            {
                Assert.Same(exception, ex);
                calls.Add("log");
            },
            ex =>
            {
                Assert.Same(exception, ex);
                calls.Add("crash-log");
            },
            () =>
            {
                calls.Add("dump");
                return "crash.dmp";
            },
            (ex, dumpPath) =>
            {
                Assert.Same(exception, ex);
                Assert.Equal("crash.dmp", dumpPath);
                calls.Add("dialog");
            },
            () => calls.Add("flush"));

        Assert.False(handled);
        Assert.Equal(["log", "crash-log", "dump", "dialog", "flush"], calls);
    }
}
