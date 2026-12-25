using System.IO;
using System.Windows.Controls;
using System.Windows.Media;
using ImageMagick;
using Images.Localization;
using Images.Services;
using Images.ViewModels;

namespace Images.Tests;

[Collection("WpfSmoke")]
public sealed class ContactSheetWindowTests
{
    private static readonly string[] Photos = [@"C:\shoot\a.jpg", @"C:\shoot\b.jpg", @"C:\shoot\c.jpg", @"C:\shoot\d.jpg", @"C:\shoot\e.jpg"];

    [Fact]
    public void Save_HandsThePhotosAndTheChosenLayoutToTheSheet()
        => WindowThread.Run(async () =>
        {
            using var temp = TestDirectory.Create();
            var output = Path.Combine(temp.Path, "sheet.jpg");
            (IReadOnlyList<string> Photos, ContactSheetOptions Options, string Output)? sent = null;
            string? opened = null;
            var viewModel = new ContactSheetViewModel(
                Photos,
                new ContactSheetOptions(TextColor: MagickColors.Red),
                () => output,
                path => opened = path,
                (photos, options, path, _, _) =>
                {
                    sent = (photos, options, path);
                    return new ContactSheetResult(true, path, photos.Count, "");
                });
            Assert.False(viewModel.OpenSheetCommand.CanExecute(null));

            viewModel.Columns = 2;
            viewModel.Size = viewModel.Sizes[2];
            viewModel.ShowFileNames = false;
            viewModel.ShowDimensions = true;
            viewModel.CornerText = "  Proof  ";
            Assert.Contains("5 photos in 2 columns and 3 rows", viewModel.LayoutText, StringComparison.Ordinal);
            await viewModel.SaveAsync();

            Assert.NotNull(sent);
            Assert.Equal(Photos, sent.Value.Photos);
            Assert.Equal(output, sent.Value.Output);
            Assert.Equal(
                new ContactSheetOptions(2, viewModel.Sizes[2].Width, viewModel.Sizes[2].Height, ShowFilename: false, ShowDimensions: true, WatermarkText: "Proof", TextColor: sent.Value.Options.TextColor),
                sent.Value.Options);
            Assert.Equal(MagickColors.Red, sent.Value.Options.TextColor);
            Assert.Equal("Saved sheet.jpg with 5 photos.", viewModel.StatusText);
            Assert.Equal(ToolStatusTone.Good, viewModel.StatusTone);

            viewModel.OpenSheetCommand.Execute(null);
            Assert.Equal(output, opened);
        });

    // V50-30: PDF pages count the photos per page in the layout line, refuse a picture file name
    // and hand the paper, margins, rows, header and footer to the writer.
    [Fact]
    public void PdfPages_ShowThePageCount_SaveOnlyAsPdf_AndHandThePageSetupToTheWriter()
        => WindowThread.Run(async () =>
        {
            using var temp = TestDirectory.Create();
            var output = Path.Combine(temp.Path, "sheet.png");
            ContactSheetOptions? sent = null;
            var photos = Enumerable.Range(1, 23).Select(i => $@"C:\shoot\{i}.jpg").ToArray();
            var viewModel = new ContactSheetViewModel(
                photos,
                new ContactSheetOptions(),
                () => output,
                _ => { },
                (list, options, path, _, _) =>
                {
                    sent = options;
                    return new ContactSheetResult(true, path, list.Count, "");
                });

            viewModel.Output = viewModel.Outputs.Single(choice => choice.IsPdf);
            viewModel.Columns = 3;
            viewModel.Rows = 4;
            viewModel.Paper = viewModel.Papers.Single(paper => paper.Paper == ContactSheetPaper.A4);
            viewModel.Landscape = true;
            viewModel.Margin = viewModel.Margins[0];
            viewModel.Header = " Smith wedding ";
            viewModel.ShowDateTaken = true;
            Assert.True(viewModel.IsPdf);
            Assert.Equal(Strings.Format(nameof(Strings.ContactSheetPdfLayoutFormat), 23, 2, 3, 4), viewModel.LayoutText);

            await viewModel.SaveAsync();
            Assert.Null(sent);
            Assert.Equal(Strings.ContactSheetPdfOnly, viewModel.StatusText);

            output = Path.Combine(temp.Path, "sheet.pdf");
            await viewModel.SaveAsync();
            Assert.NotNull(sent);
            Assert.True(sent.ShowDateTaken);
            Assert.Null(sent.WatermarkText);
            Assert.Equal(new ContactSheetPageOptions(ContactSheetPaper.A4, true, 0.25, 4, "Smith wedding", ContactSheetPageOptions.DefaultFooter), sent.Page);

            viewModel.Rows = 12;
            viewModel.Columns = 12;
            Assert.Equal(Strings.ContactSheetPdfTooSmall, viewModel.LayoutText);
            Assert.False(viewModel.SaveCommand.CanExecute(null));
        });

    [Fact]
    public void Save_WritesARealSheetAndReportsEmptyBoxes()
        => WindowThread.Run(async () =>
        {
            using var temp = TestDirectory.Create();
            var photo = Path.Combine(temp.Path, "photo.png");
            using (var image = new MagickImage(MagickColors.Blue, 32, 24) { Format = MagickFormat.Png })
                image.Write(photo);
            var broken = temp.WriteFile("broken.jpg", "not a photo");
            var output = Path.Combine(temp.Path, "sheet.png");
            var viewModel = new ContactSheetViewModel([photo, broken], new ContactSheetOptions(), () => output, _ => { });

            await viewModel.SaveAsync();

            Assert.Equal(Strings.Format(nameof(Strings.ContactSheetSavedWithGapsFormat), "sheet.png", 1, 2), viewModel.StatusText);
            Assert.Equal(ToolStatusTone.Warning, viewModel.StatusTone);
            using var sheet = new MagickImage(output);
            Assert.Contains($"{sheet.Width} by {sheet.Height} pixels", viewModel.LayoutText, StringComparison.Ordinal);
        });

    [Fact]
    public void Save_NeverReplacesAPhotoOnTheSheetOrWritesAnotherType()
        => WindowThread.Run(async () =>
        {
            var output = @"C:\Shoot\sub\..\B.jpg";
            var rendered = false;
            var viewModel = new ContactSheetViewModel(Photos, new ContactSheetOptions(), () => output, _ => { }, (_, _, path, _, _) =>
            {
                rendered = true;
                return new ContactSheetResult(true, path, 0, "");
            });

            await viewModel.SaveAsync();
            Assert.Equal(Strings.ContactSheetWouldReplacePhoto, viewModel.StatusText);

            output = @"C:\shoot\sheet.gif";
            await viewModel.SaveAsync();
            Assert.Equal(Strings.ContactSheetUnsupportedType, viewModel.StatusText);
            Assert.False(rendered);
            Assert.False(viewModel.HasSavedSheet);
        });

    [Fact]
    public void Save_CanBeCanceledAndReportsProgressAndFailures()
        => WindowThread.Run(async () =>
        {
            using var started = new ManualResetEventSlim();
            var fail = false;
            var viewModel = new ContactSheetViewModel(Photos, new ContactSheetOptions(), () => @"C:\shoot\sheet.png", _ => { }, (_, _, _, progress, token) =>
            {
                if (fail)
                    throw new IOException("The disk is full.");
                progress.Report(3);
                started.Set();
                token.WaitHandle.WaitOne(TimeSpan.FromSeconds(30));
                token.ThrowIfCancellationRequested();
                throw new InvalidOperationException("Cancel never arrived.");
            });

            var saving = viewModel.SaveAsync();
            Assert.False(viewModel.IsIdle);
            Assert.False(viewModel.SaveCommand.CanExecute(null));
            await Task.Run(() => started.Wait(TimeSpan.FromSeconds(30)));
            for (var i = 0; i < 200 && !viewModel.StatusText.Contains('3'); i++)
                await Task.Delay(10);
            Assert.Equal(Strings.Format(nameof(Strings.ContactSheetProgressFormat), 3, 5), viewModel.StatusText);
            viewModel.CancelCommand.Execute(null);
            await saving;
            Assert.Equal(Strings.ContactSheetCanceled, viewModel.StatusText);
            Assert.True(viewModel.IsIdle);

            fail = true;
            await viewModel.SaveAsync();
            Assert.Equal(ToolStatusTone.Error, viewModel.StatusTone);
            Assert.Contains("The disk is full.", viewModel.StatusText, StringComparison.Ordinal);
        });

    [Fact]
    public void Layout_SaysWhenTheSheetWouldBeTooLarge()
        => WindowThread.Run(() =>
        {
            var many = Enumerable.Range(0, 2000).Select(i => $@"C:\shoot\{i}.jpg").ToArray();
            var viewModel = new ContactSheetViewModel(many, new ContactSheetOptions(), () => null, _ => { });

            Assert.False(viewModel.CanFit);
            Assert.False(viewModel.SaveCommand.CanExecute(null));
            Assert.Equal(Strings.ContactSheetTooLarge, viewModel.LayoutText);

            viewModel.Columns = 12;
            viewModel.Size = viewModel.Sizes[0];
            Assert.Equal(12 * 220 + 20 <= 32768 && Math.Ceiling(2000 / 12d) * 194 + 20 <= 32768, viewModel.CanFit);
            return Task.CompletedTask;
        });

    [Fact]
    public void Window_ShowsTheLayoutAndUsesTheThemeColors()
        => WindowThread.Run(() =>
        {
            var window = new ContactSheetWindow(Photos, pickOutput: () => null, openFile: _ => { });
            try
            {
                WindowThread.Arrange(window);

                Assert.Equal(4, window.ColumnsCombo.SelectedItem);
                Assert.Equal(Strings.ContactSheetSizeMedium, ((ContactSheetSize)window.SizeCombo.SelectedItem).Label);
                Assert.True(window.FileNamesCheckBox.IsChecked);
                Assert.Equal(window.ViewModel.LayoutText, window.LayoutSummary.Text);
                Assert.Equal(Strings.ContactSheetReady, window.StatusText.Text);
                Assert.Equal(System.Windows.Visibility.Collapsed, window.OpenSheetButton.Visibility);

                window.ColumnsCombo.SelectedItem = 3;
                Assert.Equal(3, window.ViewModel.Columns);

                var background = ((SolidColorBrush)window.FindResource("BaseBrush")).Color;
                Assert.Equal(MagickColor.FromRgb(background.R, background.G, background.B), window.ViewModel.CreateOptions().BackgroundColor);
                Assert.NotNull(window.ViewModel.CreateOptions().TextColor);
                Assert.NotNull(window.ViewModel.CreateOptions().PlaceholderColor);
                Assert.All(
                    WindowThread.Descendants<Button>((System.Windows.DependencyObject)window.Content).Where(button => button.IsVisible),
                    button => Assert.True(button.ActualWidth > 0));
            }
            finally
            {
                window.Close();
            }

            return Task.CompletedTask;
        });
}
