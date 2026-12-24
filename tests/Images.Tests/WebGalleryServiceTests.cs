using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class WebGalleryServiceTests
{
    [Fact]
    public void Export_WritesASelfContainedPageWithCaptionsAndNoLocationInTheCopies()
    {
        using var temp = TestDirectory.Create();
        var titled = WritePhoto(temp.Path, "IMG_0001.jpg", title: "Dune & sky <dusk>");
        var untitled = WritePhoto(temp.Path, "Pier at noon.jpg", title: null);
        var output = Path.Combine(temp.Path, "gallery");

        var result = WebGalleryService.Export([titled, untitled], output, new WebGalleryOptions("Beach week"));

        Assert.Empty(result.Failed);
        Assert.Equal(2, result.Items.Count);
        var html = File.ReadAllText(result.IndexPath);
        // Nothing may leave the folder: no scheme and no protocol-relative reference anywhere on the page.
        Assert.DoesNotContain("://", html, StringComparison.Ordinal);
        Assert.DoesNotMatch(new Regex("""(src|href)\s*=\s*["']//"""), html);
        Assert.Contains("Dune &amp; sky &lt;dusk&gt;", html, StringComparison.Ordinal);
        Assert.Contains(">Pier at noon</span>", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<dusk>", html, StringComparison.Ordinal);

        foreach (Match link in Regex.Matches(html, @"(?:src|href)=""([^""]+)"""))
            Assert.True(File.Exists(Path.Combine(output, Uri.UnescapeDataString(link.Groups[1].Value))), link.Groups[1].Value);

        foreach (var item in result.Items)
        {
            using var copy = new MagickImage(item.LargePath);
            Assert.Empty(copy.GetExifProfile()?.Values.Where(value => value.Tag.ToString().StartsWith("GPS", StringComparison.Ordinal)) ?? []);
            Assert.True(File.Exists(item.ThumbnailPath));
        }
    }

    [Fact]
    public void Export_AgainReplacesOnlyItsOwnFiles()
    {
        using var temp = TestDirectory.Create();
        var first = WritePhoto(temp.Path, "a.jpg", title: null);
        var second = WritePhoto(temp.Path, "b.jpg", title: null);
        var output = Path.Combine(temp.Path, "gallery");
        var before = WebGalleryService.Export([first, second], output, new WebGalleryOptions("Trip"));
        var notes = Path.Combine(output, "notes.txt");
        var keptPhoto = Path.Combine(output, "large", "mine.jpg");
        File.WriteAllText(notes, "mine");
        File.Copy(before.Items[1].LargePath, keptPhoto);

        var after = WebGalleryService.Export([first], output, new WebGalleryOptions("Trip"));

        Assert.Equal(2, after.RemovedOldFiles);
        Assert.False(File.Exists(before.Items[1].LargePath));
        Assert.False(File.Exists(before.Items[1].ThumbnailPath));
        Assert.True(File.Exists(after.Items[0].LargePath));
        Assert.True(File.Exists(notes));
        Assert.True(File.Exists(keptPhoto));
    }

    private static string WritePhoto(string folder, string name, string? title)
    {
        var path = Path.Combine(folder, name);
        using var image = new MagickImage(MagickColors.SteelBlue, 640, 480) { Format = MagickFormat.Jpeg };
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.GPSLatitude, [new Rational(27, 1), new Rational(5, 1), new Rational(0, 1)]);
        exif.SetValue(ExifTag.GPSLatitudeRef, "N");
        exif.SetValue(ExifTag.GPSLongitude, [new Rational(82, 1), new Rational(26, 1), new Rational(0, 1)]);
        exif.SetValue(ExifTag.GPSLongitudeRef, "W");
        image.SetProfile(exif);
        if (title is not null)
        {
            var escaped = System.Security.SecurityElement.Escape(title);
            var packet = $"""
                <x:xmpmeta xmlns:x="adobe:ns:meta/"><rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
                <rdf:Description rdf:about="" xmlns:dc="http://purl.org/dc/elements/1.1/">
                <dc:title><rdf:Alt><rdf:li xml:lang="x-default">{escaped}</rdf:li></rdf:Alt></dc:title>
                </rdf:Description></rdf:RDF></x:xmpmeta>
                """;
            image.SetProfile(new XmpProfile(Encoding.UTF8.GetBytes(packet)));
        }
        image.Write(path);
        return path;
    }
}
