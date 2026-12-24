using Images.Services;

namespace Images.Tests;

public sealed class ContentKindClassifierTests
{
    [Theory]
    [InlineData("Screenshot 2026-12-24 101500.png", 800, 600, "PNG", false, ContentKinds.Screenshot)]
    [InlineData("Screenshot_20261224-101500_Chrome.jpg", 1080, 2340, "JPG", false, ContentKinds.Screenshot)]
    [InlineData("Screen Shot 2026-12-24 at 10.15.00.png", 2880, 1800, "PNG", false, ContentKinds.Screenshot)]
    [InlineData("export.png", 1920, 1080, "PNG", false, ContentKinds.Screenshot)]
    [InlineData("export.png", 1080, 1920, "PNG", false, ContentKinds.Screenshot)]
    [InlineData("IMG_0001.png", 1920, 1080, "PNG", true, null)]
    [InlineData("export.jpg", 1920, 1080, "JPG", false, null)]
    [InlineData("export.png", 1921, 1080, "PNG", false, null)]
    public void Classify_FindsScreenshotsByNameOrScreenSize(string name, int width, int height, string format, bool camera, string? expected)
    {
        Assert.Equal(expected, ContentKindClassifier.Classify(name, width, height, format, camera, palette: "blue", readText: null));
    }

    [Fact]
    public void Classify_ReadsOnlyPaperAndTellsReceiptsFromPages()
    {
        var receiptLines = new[] { "CORNER MARKET", "Milk 3.49", "Bread 2,99", "Eggs 4.19", "Total 10.67", "Thank you" };
        var pageLines = Enumerable.Repeat("The quick brown fox jumps over the lazy dog", 8).ToArray();

        Assert.Equal(new OcrTextStats(12, 6, 4), ContentKindClassifier.Count(receiptLines));
        Assert.Equal(ContentKinds.Receipt, Classify(600, 1400, "light", receiptLines));
        Assert.Equal(ContentKinds.Document, Classify(850, 1100, "gray", pageLines));
        Assert.Null(Classify(600, 1400, "light", ["One word"]));
        Assert.Null(ContentKindClassifier.Classify("p.jpg", 850, 1100, "JPG", true, "green",
            () => throw new InvalidOperationException("OCR ran on a green photo")));
    }

    private static string? Classify(int width, int height, string palette, string[] lines)
        => ContentKindClassifier.Classify("IMG_0001.jpg", width, height, "JPG", true, palette, () => ContentKindClassifier.Count(lines));
}
