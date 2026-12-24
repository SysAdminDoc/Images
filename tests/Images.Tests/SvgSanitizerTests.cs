using System.IO;
using System.Text;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class SvgSanitizerTests
{
    private const string Blue = "#0000FF";
    private const string Red = "#FF0000";

    // {0} is a red picture that exists on disk.
    [Theory]
    [InlineData("""<image width="40" height="40" href="{0}"/>""")]
    [InlineData("""<image width="40" height="40" xlink:href="{0}"/>""")]
    [InlineData("""<IMAGE width="40" height="40" HREF="{0}"/>""")]
    [InlineData("""<a href="{0}"/><image width="40" height="40"/>""")]
    [InlineData("""<image width="40" height="40" href="missing.png"/>""")]
    public void LinkedPicture_IsLeftOutAndTheRestStillRenders(string content)
    {
        using var temp = TestDirectory.Create();
        var linked = Path.Combine(temp.Path, "linked.png").Replace('\\', '/');
        CodecRuntime.Configure();
        using (var red = new MagickImage(MagickColors.Red, 40, 40))
            red.Write(linked);
        var path = temp.WriteFile("linked.svg", Svg(content.Replace("{0}", linked)));

        Assert.Equal(Blue, CenterColor(path));
    }

    // {0} reaches a red picture on disk through "#/..", {1} is a red-free picture inside the file.
    [Theory]
    [InlineData("""<image width="40" height="40" xlink:href="{1}" href="{0}"/>""")]
    [InlineData("""<image width="40" height="40" href="{1}" xlink:href="{0}"/>""")]
    [InlineData("""<image width="40" height="40" HREF="{1}" href="{0}"/>""")]
    [InlineData("""<image width="40" height="40" href="{1}"><a href="{0}"/></image>""")]
    [InlineData("""<a href="{0}"/><image width="40" height="40" x:href="{1}"/>""")]
    public void EmbeddedPictureWithASecondReference_ShowsOnlyTheEmbeddedOne(string content)
    {
        // The reference is relative to the current directory, so the red picture has to sit on its drive.
        using var temp = TestDirectory.CreateOnDriveOf(Environment.CurrentDirectory);
        var linked = Path.Combine(temp.Path, "a.png");
        CodecRuntime.Configure();
        using (var red = new MagickImage(MagickColors.Red, 40, 40))
            red.Write(linked);
        var reference = "#/../" + Path.GetRelativePath(Environment.CurrentDirectory, linked).Replace('\\', '/');
        Assert.True(File.Exists(reference));
        using var lime = new MagickImage(MagickColors.Lime, 40, 40);
        var embedded = "data:image/png;base64," + lime.ToBase64(MagickFormat.Png);
        var path = temp.WriteFile("two.svg", Svg(content.Replace("{0}", reference).Replace("{1}", embedded)));

        Assert.Equal("#00FF00", CenterColor(path));
    }

    [Theory]
    [InlineData("""<image width="40" height="40" href="//host/share/a.png"/>""")]
    [InlineData("""<image width="40" height="40" href="\\host\share\a.png"/>""")]
    [InlineData("""<image width="40" height="40" href="png://host/share/a.png"/>""")]
    [InlineData("""<use href="//host/share/a.svg#x"/>""")]
    [InlineData("""<rect width="4" height="4" fill="url(//host/share/a.png)"/>""")]
    [InlineData("""<rect width="4" height="4" style="fill:\\host\share\a.png"/>""")]
    [InlineData("""<text font-family="//host/share/a.ttf">x</text>""")]
    [InlineData("""<style>.a{fill:url(//host/share/a.png)}</style>""")]
    [InlineData("""<style><![CDATA[@import "\\host\share\a.css";]]></style>""")]
    [InlineData("""<g href="&#47;&#47;host/share/a.png" mask="&#x5c;&#x5c;host\share\a.png"/>""")]
    public void NetworkPath_NeverReachesTheRenderer(string content)
    {
        var sanitized = Sanitize(Svg(content));

        Assert.DoesNotContain("//host", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain(@"\\host", sanitized, StringComparison.Ordinal);
    }

    [Fact]
    public void NetworkPathInADocumentEntity_NeverReachesTheRenderer()
    {
        var sanitized = Sanitize(
            """<!DOCTYPE svg [<!ENTITY s "/"><!ENTITY h "&s;&s;host/share/a.png">]>""" +
            Svg("""<image width="40" height="40" href="&h;"/><rect width="4" height="4" fill="url(&h;)"/>"""));

        Assert.DoesNotContain("//host", sanitized, StringComparison.Ordinal);
        Assert.DoesNotContain("ENTITY", sanitized, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("application/pdf")]
    [InlineData("application/postscript")]
    [InlineData("image/svg+xml")]
    [InlineData("image/x-eps")]
    public void EmbeddedDocument_IsLeftOut(string mediaType)
    {
        var data = Convert.ToBase64String("%PDF-1.4"u8);

        var sanitized = Sanitize(Svg($"""<image width="40" height="40" href="data:{mediaType};base64,{data}"/>"""));

        Assert.DoesNotContain("data:", sanitized, StringComparison.Ordinal);
    }

    [Fact]
    public void EmbeddedPictureWithDrawingCommandsAppended_IsLeftOut()
    {
        var sanitized = Sanitize(Svg(
            """<image width="40" height="40" href="data:image/png;base64,AAAA&quot; image over 0,0 9,9 &quot;C:/a.pdf"/>"""));

        Assert.DoesNotContain("a.pdf", sanitized, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("href")]
    [InlineData("xlink:href")] // the prefix isn't declared, as in many snippets copied out of a page
    public void EmbeddedPicture_StillRenders(string attribute)
    {
        using var temp = TestDirectory.Create();
        CodecRuntime.Configure();
        using var red = new MagickImage(MagickColors.Red, 40, 40);
        var data = red.ToBase64(MagickFormat.Png);
        var path = temp.WriteFile("embedded.svg", Svg($"""<image width="40" height="40" {attribute}="data:image/png;base64,{data}"/>"""));

        Assert.Equal(Red, CenterColor(path));
    }

    [Fact]
    public void ReusedShapesStylesAndDocumentEntities_StillRender()
    {
        using var temp = TestDirectory.Create();
        var path = temp.WriteFile("shapes.svg",
            """<!DOCTYPE svg PUBLIC "-//W3C//DTD SVG 1.1//EN" "http://www.w3.org/Graphics/SVG/1.1/DTD/svg11.dtd" [<!ENTITY size "40">]>""" +
            Svg("""<style>.r{fill:#ff0000}</style><rect class="r" width="&size;" height="20"/><defs><rect id="s" y="20" fill="#ff0000" width="&size;" height="20"/></defs><use xlink:href="#s" xmlns:xlink="http://www.w3.org/1999/xlink"/>"""));

        using var image = MagickSafeReader.Read(path);
        using var pixels = image.GetPixels();
        Assert.Equal(Red, pixels.GetPixel(20, 10).ToColor()?.ToHexString());
        Assert.Equal(Red, pixels.GetPixel(20, 30).ToColor()?.ToHexString());
    }

    [Fact]
    public void DeclaredWindowsCodePage_StillOpens()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "legacy.svg");
        File.WriteAllText(
            path,
            """<?xml version="1.0" encoding="windows-1252"?>""" + Svg("<title>Caf\u00e9</title>"),
            Encoding.GetEncoding(1252));

        Assert.Equal(Blue, CenterColor(path));
    }

    [Fact]
    public void DamagedDocument_FailsLikeAnyOtherDamagedPicture()
    {
        using var temp = TestDirectory.Create();
        var path = temp.WriteFile("damaged.svg", "<svg><g></svg>");

        Assert.Throws<MagickCorruptImageErrorException>(() => MagickSafeReader.Read(path));
    }

    private static string Svg(string content)
        => $"""<svg xmlns="http://www.w3.org/2000/svg" width="40" height="40"><rect width="40" height="40" fill="blue"/>{content}</svg>""";

    private static string Sanitize(string svg)
    {
        using var source = new MemoryStream(Encoding.UTF8.GetBytes(svg));
        using var sanitized = SvgSanitizer.Sanitize(source);
        return Encoding.UTF8.GetString(sanitized.ToArray());
    }

    private static string? CenterColor(string path)
    {
        using var image = MagickSafeReader.Read(path);
        return image.GetPixels().GetPixel((int)image.Width / 2, (int)image.Height / 2).ToColor()?.ToHexString();
    }
}
