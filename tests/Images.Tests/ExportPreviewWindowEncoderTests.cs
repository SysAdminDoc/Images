using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Images.Localization;
using Images.Services;

namespace Images.Tests;

// The window is built but never shown.
[Collection("WpfSmoke")]
public sealed class ExportPreviewWindowEncoderTests
{
    [Fact]
    public void EncoderControls_ShowOnlyTheChosenFormatsControls_WhenItsEncoderIsStaged()
    {
        RunOnStaWithTheme(() =>
        {
            var window = CreateWindow(".png", Staged);
            try
            {
                var panels = new Dictionary<string, FrameworkElement>
                {
                    [".png"] = window.PngEncoderControls,
                    [".webp"] = window.WebPEncoderControls,
                    [".avif"] = window.AvifEncoderControls,
                    [".jxl"] = window.JxlEncoderControls,
                };

                foreach (var (extension, panel) in panels)
                {
                    window.ExtensionBox.Text = extension;
                    var pin = ExportEncoderRuntime.Pins.Single(candidate => candidate.Extension == extension);

                    Assert.Equal(Visibility.Visible, window.EncoderControls.Visibility);
                    Assert.Equal(Visibility.Visible, panel.Visibility);
                    Assert.All(panels.Values.Where(other => !ReferenceEquals(other, panel)), other =>
                        Assert.Equal(Visibility.Collapsed, other.Visibility));
                    Assert.Equal(
                        Strings.Format(nameof(Strings.ExportPreviewEncoderFormat), pin.Name, pin.Version),
                        window.EncoderText.Text);
                }
            }
            finally
            {
                window.Close();
            }

            return Task.CompletedTask;
        });
    }

    [Fact]
    public void EncoderControls_StayHidden_WhenTheEncoderIsNotStagedOrTheFormatHasNone()
    {
        RunOnStaWithTheme(() =>
        {
            var notStaged = CreateWindow(".png", ExportEncoderServiceTests.MissingEncoder);
            var staged = CreateWindow(".jpg", Staged);
            try
            {
                foreach (var extension in new[] { ".png", ".webp", ".avif", ".jxl" })
                {
                    notStaged.ExtensionBox.Text = extension;
                    Assert.Equal(Visibility.Collapsed, notStaged.EncoderControls.Visibility);
                }

                foreach (var extension in new[] { ".jpg", ".tif", ".bmp" })
                {
                    staged.ExtensionBox.Text = extension;
                    Assert.Equal(Visibility.Collapsed, staged.EncoderControls.Visibility);
                }
            }
            finally
            {
                notStaged.Close();
                staged.Close();
            }

            return Task.CompletedTask;
        });
    }

    [Fact]
    public void BuildPreview_SendsTheChosenControls_OnlyWhenTheEncoderIsStaged()
    {
        RunOnStaWithTheme(async () =>
        {
            ExportPreviewRequest? stagedRequest = null;
            ExportPreviewRequest? missingRequest = null;
            var staged = CreateWindow(".avif", Staged, request => stagedRequest = request);
            var missing = CreateWindow(".avif", ExportEncoderServiceTests.MissingEncoder, request => missingRequest = request);
            try
            {
                staged.AvifLosslessCheck.IsChecked = true;
                staged.AvifSpeedSlider.Value = 3;
                staged.AvifChromaCombo.SelectedIndex = 1;
                missing.AvifLosslessCheck.IsChecked = true;

                await staged.BuildPreviewAsync().WaitAsync(TimeSpan.FromSeconds(5));
                await missing.BuildPreviewAsync().WaitAsync(TimeSpan.FromSeconds(5));

                Assert.NotNull(stagedRequest);
                Assert.Equal(".avif", stagedRequest!.Extension);
                Assert.Equal(
                    ExportEncoderSettings.Default with
                    {
                        AvifLossless = true,
                        AvifSpeed = 3,
                        AvifChroma = AvifChromaSubsampling.Yuv444
                    },
                    stagedRequest.Encoder);
                Assert.NotNull(missingRequest);
                Assert.Null(missingRequest!.Encoder);
            }
            finally
            {
                staged.Close();
                missing.Close();
            }
        });
    }

    [Fact]
    public void BestOf_ListsEveryTry_AndSetsTheFormatAndQualityToTheWinner()
    {
        RunOnStaWithTheme(async () =>
        {
            ExportPreviewRequest? lastRequest = null;
            var window = CreateWindow(".png", ExportEncoderServiceTests.MissingEncoder, request => lastRequest = request);
            try
            {
                window.BestOfTargetBox.Text = "85";
                // Only JPEG XL at 90 and AVIF at 90 reach 85 with these stand-in scores, and JPEG XL
                // gets there on its second try, so eleven tries in all.
                await window.RunBestOfAsync((_, _, extension, quality, _) => extension switch
                {
                    ".jxl" or ".avif" => quality - 5,
                    _ => 0
                });

                var tries = window.BestOfList.Items.Cast<BestOfCandidate>().ToArray();
                Assert.Equal(11, tries.Length);
                var winner = tries.Where(candidate => candidate.MeetsTarget).MinBy(candidate => candidate.Bytes)!;
                Assert.Contains(winner.Format + winner.Quality, new[] { "JPEG XL90", "AVIF90" });
                Assert.Equal(winner.Extension, window.ExtensionBox.Text);
                Assert.Equal(winner.Quality, window.QualitySlider.Value);
                Assert.Equal(winner.Extension, lastRequest?.Extension);
                Assert.Equal(Visibility.Collapsed, window.BestOfStopButton.Visibility);
                Assert.True(window.BestOfButton.IsEnabled);
                Assert.Contains(winner.Format, window.StatusText.Text);

                window.BestOfTargetBox.Text = "101";
                await window.RunBestOfAsync((_, _, _, _, _) => throw new InvalidOperationException("A bad target must not start a run."));
                Assert.Equal(Strings.ExportPreviewBestOfInvalid, window.StatusText.Text);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void ChoosingAPreset_PutsTheEncoderControlsBackToTheirDefaults()
    {
        RunOnStaWithTheme(() =>
        {
            var window = CreateWindow(".jxl", Staged);
            try
            {
                window.JxlLosslessCheck.IsChecked = true;
                window.JxlEffortSlider.Value = 9;

                window.PresetCombo.SelectedItem = ExportPreviewPreset.Defaults.Single(preset => preset.Extension == ".webp");
                window.PresetCombo.SelectedItem = ExportPreviewPreset.Defaults.Single(preset => preset.Extension == ".jxl");

                Assert.False(window.JxlLosslessCheck.IsChecked);
                Assert.Equal(ExportEncoderSettings.Default.JxlEffort, window.JxlEffortSlider.Value);
                Assert.Equal("7", window.JxlEffortText.Text);
            }
            finally
            {
                window.Close();
            }

            return Task.CompletedTask;
        });
    }

    private static ExportEncoderStatus Staged(ExportEncoderKind kind)
    {
        var pin = ExportEncoderRuntime.Pins.First(candidate => candidate.Kind == kind);
        return new ExportEncoderStatus(pin, @"C:\staged\" + pin.Executable, ExportEncoderHashState.Matches, pin.ExecutableSha256, null);
    }

    private static ExportPreviewWindow CreateWindow(
        string extension,
        Func<ExportEncoderKind, ExportEncoderStatus> inspectEncoder,
        Action<ExportPreviewRequest>? captureRequest = null)
    {
        var source = ExportEncoderIntegrationTests.Bitmap(4, 4);
        return new ExportPreviewWindow(
            source,
            sourcePath: null,
            initialExtension: extension,
            buildPreview: (_, _, request, _) =>
            {
                captureRequest?.Invoke(request);
                return BuildResult(source, request.Extension.TrimStart('.').ToUpperInvariant());
            },
            inspectEncoder: inspectEncoder);
    }

    private static ExportPreviewResult BuildResult(BitmapSource previewImage, string format)
        => new(
            previewImage,
            new ExportPreviewSummary(
                SourceBytes: 64,
                EstimatedBytes: 32,
                Width: (uint)previewImage.PixelWidth,
                Height: (uint)previewImage.PixelHeight,
                FormatText: format,
                QualityText: "90",
                SourceSizeText: "64 B",
                EstimatedSizeText: "32 B",
                DeltaText: "-32 B",
                Warnings: [],
                C2paHandoff: C2paExportHandoff.Omitted(
                    C2paExportReason.SourceHasNoManifest,
                    "C2PA not written",
                    "No source Content Credentials were found.")));

    private static void RunOnStaWithTheme(Func<Task> action)
    {
        Exception? failure = null;
        Dispatcher? dispatcher = null;
        var thread = new Thread(() =>
        {
            dispatcher = Dispatcher.CurrentDispatcher;
            SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext(dispatcher));
            // Never shut down: later window tests share it, and Show() does nothing once it has been.
            var application = Application.Current ?? new Application
            {
                ShutdownMode = ShutdownMode.OnExplicitShutdown
            };

            try
            {
                application.Resources.MergedDictionaries.Clear();
                application.Resources.MergedDictionaries.Add(
                    (ResourceDictionary)Application.LoadComponent(
                        new Uri("/Images;component/Themes/DarkTheme.xaml", UriKind.Relative)));

                Task task;
                try
                {
                    task = action();
                }
                catch (Exception ex)
                {
                    task = Task.FromException(ex);
                }

                task.ContinueWith(
                    completed =>
                    {
                        if (completed.IsFaulted)
                            failure = completed.Exception?.GetBaseException() ?? completed.Exception;
                        else if (completed.IsCanceled)
                            failure = new TaskCanceledException(completed);

                        dispatcher.BeginInvokeShutdown(DispatcherPriority.Background);
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.None,
                    TaskScheduler.FromCurrentSynchronizationContext());
                Dispatcher.Run();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        if (!thread.Join(TimeSpan.FromSeconds(20)))
        {
            dispatcher?.BeginInvokeShutdown(DispatcherPriority.Send);
            throw new TimeoutException("Timed out while running export preview window test on an STA dispatcher.");
        }

        if (failure is not null)
            ExceptionDispatchInfo.Capture(failure).Throw();
    }
}
