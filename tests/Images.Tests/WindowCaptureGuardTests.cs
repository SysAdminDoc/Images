using System.IO;
using System.Windows;
using System.Windows.Interop;
using Images.Services;
using Images.ViewModels;

namespace Images.Tests;

// The guard is one switch for the whole app, so this runs apart from the other window tests.
[Collection("WpfSmoke")]
public sealed class WindowCaptureGuardTests
{
    // V140-180: off by default; on, a window reports the exclude-from-capture affinity; off again,
    // it's capturable at once.
    [Fact]
    public void TheSwitch_IsOffByDefault_AndSetsAndClearsTheCaptureAffinity()
    {
        using var temp = TestDirectory.Create();
        var settings = new SettingsService(Path.Combine(temp.Path, "settings.db"));

        WindowThread.Run(() =>
        {
            var viewModel = new SettingsViewModel(settings);
            var window = new Window { Width = 200, Height = 120, ShowInTaskbar = false };
            new WindowInteropHelper(window).EnsureHandle();
            try
            {
                Assert.False(viewModel.ExcludeFromCapture);
                Assert.True(WindowCaptureGuard.Apply(window));
                Assert.Equal(WindowCaptureGuard.WdaNone, WindowCaptureGuard.GetAffinity(window));

                viewModel.ExcludeFromCapture = true;
                Assert.True(WindowCaptureGuard.Apply(window));
                Assert.Equal(WindowCaptureGuard.WdaExcludeFromCapture, WindowCaptureGuard.GetAffinity(window));
                Assert.True(settings.GetBool(Keys.ExcludeFromCapture, false));

                viewModel.ExcludeFromCapture = false;
                Assert.True(WindowCaptureGuard.Apply(window));
                Assert.Equal(WindowCaptureGuard.WdaNone, WindowCaptureGuard.GetAffinity(window));
            }
            finally
            {
                WindowCaptureGuard.SetEnabled(false);
                window.Close();
            }
        });
    }
}
