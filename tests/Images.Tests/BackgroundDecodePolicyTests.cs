using System.IO;
using Images.Services;

namespace Images.Tests;

public sealed class BackgroundDecodePolicyTests
{
    [Theory]
    [InlineData("photo.png", "SIMPLE  =                    T", "FITS")]
    [InlineData("photo.jpg", "#?RADIANCE\nFORMAT=32-bit_rle_rgbe\n", "HDR")]
    [InlineData("photo.png", "LBLSIZE=512 FORMAT='BYTE'", "VICAR")]
    [InlineData("drawing.svg", "<svg xmlns=\"http://www.w3.org/2000/svg\"/>", "SVG")]
    [InlineData("scan.pct", "anything", "PICT")]
    public void GetHeldType_LoopProneDecoder_WaitsForAnExplicitOpen(string name, string content, string expected)
    {
        using var temp = TestDirectory.Create();
        var path = temp.WriteFile(name, content);

        Assert.Equal(expected, BackgroundDecodePolicy.GetHeldType(path));
    }

    [Fact]
    public void GetHeldType_OrdinaryPhoto_MayBeDecodedInTheBackground()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "photo.png");
        using (var image = new ImageMagick.MagickImage(ImageMagick.MagickColors.Red, 4, 4))
            image.Write(path, ImageMagick.MagickFormat.Png);

        Assert.Null(BackgroundDecodePolicy.GetHeldType(path));
    }
}
