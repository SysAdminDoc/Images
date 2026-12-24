using Images.Services;

namespace Images.Tests;

public sealed class SupportBundleRedactionTests
{
    [Theory]
    [InlineData(@"Loaded C:\Users\Jane Doe\Pictures\Divorce scans (2024)\Zoë beach.jpg in 34 ms", " in 34 ms")]
    [InlineData(@"Opening \\nas\Family Photos\Grand-mère\IMG 0001.JPG", "Opening ")]
    [InlineData(@"Shell target file:///C:/Users/Jane%20Doe/Divorce scans/x y.png, done", ", done")]
    [InlineData(@"Saved ""C:\Users\Jane Doe\Divorce scans\beach day.png"" to the catalog", " to the catalog")]
    [InlineData(@"Could not find file 'C:\Users\Jane Doe\Divorce scans\Zoë (1).webp'.", "Could not find file ")]
    [InlineData(@"Scanning C:\Users\Jane Doe\Divorce scans\Family", "Scanning ")]
    public void SanitizeText_PathsWithSpaces_LeaveNoFolderOrFileName(string line, string kept)
    {
        var sanitized = SupportBundleService.SanitizeText(line);

        foreach (var name in new[] { "Jane", "Doe", "Divorce", "scans", "Zoë", "beach", "nas", "Family", "Grand", "IMG", "x y" })
            Assert.DoesNotContain(name, sanitized);
        Assert.Contains(kept, sanitized);
        Assert.Contains("%PATH%", sanitized);
    }
}
