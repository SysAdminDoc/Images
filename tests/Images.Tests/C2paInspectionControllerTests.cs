using System.IO;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows.Threading;
using Images.Localization;
using Images.Services;
using Images.ViewModels;

namespace Images.Tests;

public sealed class C2paInspectionControllerTests
{
    [Fact]
    public void Refresh_WhenReaderThrows_SurfacesFailureStatus()
    {
        RunOnSta(() =>
        {
            var path = @"C:\photos\credentialed.jpg";
            using var controller = new C2paInspectionController(
                Dispatcher.CurrentDispatcher,
                isDisposed: () => false,
                currentPath: () => path,
                readManifest: _ => throw new IOException("tool failure"),
                inspectRuntime: () => new C2paToolRuntimeStatus(
                    Available: true,
                    ExecutablePath: @"C:\Tools\c2patool.exe",
                    Source: "test",
                    Version: "test",
                    Sha256: "sha256:test",
                    StatusText: "ready"),
                timeout: TimeSpan.FromSeconds(10));

            controller.Refresh(path);
            PumpUntil(() => !controller.IsLoading);

            Assert.Equal(C2paStatus.Error, controller.Result?.Status);
            Assert.Equal("C2PA inspection failed.", controller.StatusText);
        });
    }

    [Fact]
    public void Refresh_CawgIdentityUntrusted_ShowsTheUntrustedSignerBadgeAndAnIdentityLine()
    {
        RunOnSta(() =>
        {
            var path = @"C:\photos\C_with_CAWG_data.jpg";
            using var controller = new C2paInspectionController(
                Dispatcher.CurrentDispatcher,
                isDisposed: () => false,
                currentPath: () => path,
                readManifest: _ => C2paManifestService.ParseManifestJson(
                    C2paManifestServiceTests.CawgFixtureOutput(), C2paTrustListKind.C2pa),
                inspectRuntime: () => new C2paToolRuntimeStatus(true, @"C:\Tools\c2patool.exe", "test", "test", "sha256:test", "ready"),
                timeout: TimeSpan.FromSeconds(10));

            controller.Refresh(path);
            PumpUntil(() => !controller.IsLoading);

            Assert.Equal(Strings.C2paTrustSignedUntrusted, controller.TrustBadgeText);
            Assert.Equal("Creator identity couldn't be verified", controller.IdentityStatusText);
        });
    }

    [Fact]
    public void Refresh_ABareJpegXlCodestream_ShowsTheCantHoldNote_AndAContainerWithoutCredentialsShowsNothing()
    {
        using var temp = TestDirectory.Create();
        const string codestream = "ff0a414024080001006c004b188b1500d48831deddc53bc0dee1bc00c0fb3cd92015059c062c";
        var bare = Path.Combine(temp.Path, "bare.jxl");
        var boxed = Path.Combine(temp.Path, "boxed.jxl");
        File.WriteAllBytes(bare, Convert.FromHexString(codestream));
        File.WriteAllBytes(boxed, Convert.FromHexString(
            "0000000c4a584c200d0a870a00000014667479706a786c20000000006a786c200000002e6a786c63" + codestream));

        RunOnSta(() =>
        {
            var path = bare;
            using var controller = new C2paInspectionController(
                Dispatcher.CurrentDispatcher,
                isDisposed: () => false,
                currentPath: () => path,
                readManifest: file => C2paManifestService.Read(
                    file,
                    executableOverride: @"C:\Tools\c2patool.exe",
                    processRunner: _ => (1, "", "Error: No claim found"),
                    trustListDirectory: temp.Path),
                inspectRuntime: () => new C2paToolRuntimeStatus(true, @"C:\Tools\c2patool.exe", "test", "test", "sha256:test", "ready"),
                timeout: TimeSpan.FromSeconds(10));

            controller.Refresh(path);
            PumpUntil(() => !controller.IsLoading);

            Assert.Equal(Strings.C2paJxlCodestreamCannotHold, controller.CredentialsNoteText);
            Assert.True(controller.ShowsPanel);

            path = boxed;
            controller.Refresh(path);
            PumpUntil(() => !controller.IsLoading);

            Assert.Equal(C2paStatus.NoManifest, controller.Result?.Status);
            Assert.Equal("", controller.CredentialsNoteText);
            Assert.False(controller.ShowsPanel);
        });
    }

    private static void PumpUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow >= deadline)
                throw new TimeoutException("Timed out while waiting for dispatcher work.");

            PumpFor(TimeSpan.FromMilliseconds(10));
        }
    }

    private static void PumpFor(TimeSpan interval)
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = interval
        };

        timer.Tick += (_, _) =>
        {
            timer.Stop();
            frame.Continue = false;
        };

        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void RunOnSta(Action action)
    {
        Exception? exception = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                exception = ex;
            }
            finally
            {
                WindowThread.EndDispatcher();
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (exception is not null)
            ExceptionDispatchInfo.Capture(exception).Throw();
    }
}
