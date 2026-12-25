using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Xps.Packaging;
using ImageMagick;
using Images.Localization;
using Images.Services;
using Images.ViewModels;

namespace Images.Tests;

[Collection("WpfSmoke")]
public sealed class PrintServiceTests
{
    [Fact]
    public void ServiceClassExists()
    {
        Assert.NotNull(typeof(PrintService));
        Assert.True(typeof(PrintService).IsAbstract && typeof(PrintService).IsSealed);
    }

    // V140-222: a wide photo asks for a landscape page and the dialog's printable area turns with
    // it; a tall or square photo stays portrait. Nothing is printed.
    [Theory]
    [InlineData(300, 200, true)]
    [InlineData(200, 300, false)]
    [InlineData(250, 250, false)]
    public void ASinglePhoto_AsksForThePageOrientationOfItsShape(int width, int height, bool landscape)
    {
        try
        {
            using var queue = System.Printing.LocalPrintServer.GetDefaultPrintQueue();
        }
        catch (System.Printing.PrintQueueException)
        {
            Assert.Skip("This PC has no default printer.");
        }

        WindowThread.Run(() =>
        {
            var dialog = new PrintDialog();
            var source = System.Windows.Media.Imaging.BitmapSource.Create(
                width, height, 96, 96, System.Windows.Media.PixelFormats.Gray8, null, new byte[width * height], width);

            PrintService.AskForOrientation(dialog, source);

            Assert.Equal(landscape ? System.Printing.PageOrientation.Landscape : System.Printing.PageOrientation.Portrait, dialog.PrintTicket.PageOrientation);
            Assert.Equal(landscape, dialog.PrintableAreaWidth > dialog.PrintableAreaHeight);
        });
    }

    // V50-31: nine photos at 3 x 3 on Letter are one page with even margins and each photo
    // centered in its cell, and the page goes through the XPS path printers are fed with.
    [Fact]
    public void NinePhotosAt3x3OnLetter_AreOnePageWithEvenMarginsAndCenteredCells()
        => WindowThread.Run(() =>
        {
            using var temp = TestDirectory.Create();
            var photos = new List<string>();
            using (var photo = new MagickImage(MagickColors.Teal, 600, 400))
            {
                for (var i = 0; i < 9; i++)
                {
                    photos.Add(Path.Combine(temp.Path, $"photo-{i}.jpg"));
                    photo.Write(photos[^1], MagickFormat.Jpeg);
                }
            }

            var options = new ContactSheetOptions(Columns: 3, ShowFilename: false, Page: new ContactSheetPageOptions(ContactSheetPaper.Letter, false, 0.5, 3, "", ""));
            var plan = new ContactSheetService().PlanPages(photos, options);
            var paginator = new PhotoLayoutPaginator(plan, options, PrintAlignment.Center, false, new DateTime(2026, 12, 25));

            Assert.Equal(1, paginator.PageCount);
            using var page = paginator.GetPage(0);
            Assert.Equal(new Size(816, 1056), page.Size);
            var images = ((Canvas)page.Visual).Children.OfType<Image>().ToArray();
            Assert.Equal(9, images.Length);

            var left = images.Min(Canvas.GetLeft);
            var right = page.Size.Width - images.Max(image => Canvas.GetLeft(image) + image.Width);
            var top = images.Min(Canvas.GetTop);
            var bottom = page.Size.Height - images.Max(image => Canvas.GetTop(image) + image.Height);
            Assert.Equal(left, right, 1);
            Assert.Equal(top, bottom, 1);
            Assert.Equal(48, left, 1);

            var layout = plan.Layout!;
            for (var i = 0; i < images.Length; i++)
            {
                var cell = plan.Cells[i];
                Assert.Equal((layout.CellX(cell.Column) + layout.CellWidth / 2) * PrintService.DipPerPoint, Canvas.GetLeft(images[i]) + images[i].Width / 2, 1);
                Assert.Equal((layout.CellY(cell.Row) + layout.PictureHeight / 2) * PrintService.DipPerPoint, Canvas.GetTop(images[i]) + images[i].Height / 2, 1);
            }

            var xps = Path.Combine(temp.Path, "layout.xps");
            using (var document = new XpsDocument(xps, FileAccess.ReadWrite))
                XpsDocument.CreateXpsDocumentWriter(document).Write(paginator);
            using var written = new XpsDocument(xps, FileAccess.Read);
            var pages = written.GetFixedDocumentSequence().References.Single().GetDocument(false).Pages;
            Assert.Single(pages);
        });

    // V50-31: a print size fits as many as the paper holds, turned when that fits more, says so
    // when it doesn't fit at all, and the print button hands the pages and page setup over.
    [Fact]
    public void APrintSize_FitsWhatThePaperHolds_AndPrintHandsThePagesOver()
        => WindowThread.Run(async () =>
        {
            (int Pages, ContactSheetPageOptions Page)? sent = null;
            var viewModel = new PrintLayoutViewModel(
                Enumerable.Range(1, 5).Select(i => $@"C:\shoot\{i}.jpg").ToArray(),
                (paginator, page, _) =>
                {
                    sent = (paginator.PageCount, page);
                    return Task.FromResult(true);
                });
            viewModel.Paper = viewModel.Papers.Single(paper => paper.Paper == ContactSheetPaper.Letter);
            viewModel.Preset = viewModel.Presets.Single(preset => preset.WidthInches == 4 && preset.HeightInches == 6);
            viewModel.Margin = viewModel.Margins[0];

            Assert.Equal(Strings.Format(nameof(Strings.ContactSheetPdfLayoutFormat), 5, 3, 1, 2), viewModel.LayoutText);
            await viewModel.PrintAsync();
            Assert.NotNull(sent);
            Assert.Equal(3, sent.Value.Pages);
            Assert.Equal((4.0, 6.0, 0.25), (sent.Value.Page.PrintWidthInches, sent.Value.Page.PrintHeightInches, sent.Value.Page.MarginInches));
            Assert.Equal(Strings.PrintLayoutSent, viewModel.StatusText);

            viewModel.Preset = viewModel.Presets.Single(preset => preset.WidthInches == 8);
            viewModel.Margin = viewModel.Margins[2];
            Assert.Equal(Strings.PrintLayoutSizeDoesNotFit, viewModel.LayoutText);
            Assert.False(viewModel.CanPrint);
        });
}
