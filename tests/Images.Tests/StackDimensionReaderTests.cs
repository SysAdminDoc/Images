using System.IO;
using System.Windows.Media.Imaging;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class StackDimensionReaderTests
{
    private const int Channels = 2;
    private const int Slices = 5;
    private const int Frames = 3;

    private const string OmeDescription =
        """
        <?xml version="1.0" encoding="UTF-8"?>
        <OME xmlns="http://www.openmicroscopy.org/Schemas/OME/2016-06">
          <Image ID="Image:0">
            <Pixels ID="Pixels:0" DimensionOrder="XYCZT" Type="uint16" SizeX="8" SizeY="8" SizeC="2" SizeZ="5" SizeT="3">
              <Channel ID="Channel:0:0" Name="GFP" Color="16711935" SamplesPerPixel="1" />
              <Channel ID="Channel:0:1" Name="DAPI" Color="-16711681" SamplesPerPixel="1" />
              <TiffData />
            </Pixels>
          </Image>
        </OME>
        """;

    private const string ImageJDescription =
        "ImageJ=1.54f\nimages=30\nchannels=2\nslices=5\nframes=3\nhyperstack=true\nmode=composite\n";

    // Every page holds one value that names its channel, slice and time point, so the composite
    // shows whether the right pages were picked.
    private static ushort PlaneValue(int channel, int slice, int frame) => (ushort)(1000 * channel + 100 * slice + 10 * frame + 5);

    [Theory]
    [InlineData(OmeDescription, StackDescriptionKind.OmeXml, "GFP")]
    [InlineData(ImageJDescription, StackDescriptionKind.ImageJ, "Channel 1")]
    public void Hyperstack_MapsChannelsSlicesAndFramesToPages_AndCompositesTheChosenOnes(
        string description, StackDescriptionKind kind, string firstChannelName)
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "stack.tif");
        WriteStack(path, description);

        var stack = StackDimensionReader.TryRead(path, Channels * Slices * Frames);

        Assert.NotNull(stack);
        Assert.Equal((Channels, Slices, Frames, kind), (stack.Channels, stack.Slices, stack.Frames, stack.Kind));
        Assert.Equal(firstChannelName, stack.ChannelInfo[0].Name);
        // Channels change fastest, then slices, then time points (XYCZT).
        Assert.Equal(1 + Channels * (2 + Slices * 1), stack.PageFor(1, 2, 1));
        Assert.Equal((1, 2, 1), stack.PositionOf(15));

        var green = stack.ChannelInfo[0].Color;
        var magenta = stack.ChannelInfo[1].Color;
        Assert.Equal((0, 255, 0), (green.R, green.G, green.B));
        Assert.Equal((255, 0, 255), (magenta.R, magenta.G, magenta.B));

        var layers = Enumerable.Range(0, Channels)
            .Select(channel => (StackCompositor.ReadPlane(path, stack.PageFor(channel, 2, 1)), stack.ChannelInfo[channel].Color))
            .ToList();
        var composite = StackCompositor.Render(layers, 0, 2000);

        // DAPI's 1215 lights red and blue, GFP's 215 lights green, each stretched over 0 to 2000.
        var pixel = Pixel(composite);
        Assert.Equal((Expected(1215), Expected(215), Expected(1215)), pixel);

        var gfpOnly = StackCompositor.Render([layers[0]], 0, 2000);
        Assert.Equal((0, Expected(215), 0), Pixel(gfpOnly));
    }

    [Fact]
    public void PlainMultiPageTiff_StaysAPageList()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "pages.tif");
        using (var pages = new MagickImageCollection())
        {
            for (var i = 0; i < 3; i++)
                pages.Add(new MagickImage(new MagickColor((ushort)(i * 9000), (ushort)(i * 9000), (ushort)(i * 9000)), 8, 8));
            pages.Write(path, MagickFormat.Tiff);
        }

        Assert.Null(StackDimensionReader.TryRead(path, 3));
    }

    private static byte Expected(int value) => (byte)Math.Round(value / 2000.0 * 255);

    private static (byte R, byte G, byte B) Pixel(BitmapSource bitmap)
    {
        var bytes = new byte[4];
        bitmap.CopyPixels(new System.Windows.Int32Rect(3, 3, 1, 1), bytes, 4, 0);
        return (bytes[2], bytes[1], bytes[0]);
    }

    private static void WriteStack(string path, string description)
    {
        using var pages = new MagickImageCollection();
        for (var frame = 0; frame < Frames; frame++)
        {
            for (var slice = 0; slice < Slices; slice++)
            {
                for (var channel = 0; channel < Channels; channel++)
                {
                    var value = PlaneValue(channel, slice, frame);
                    var page = new MagickImage(new MagickColor(value, value, value), 8, 8)
                    {
                        ColorType = ColorType.Grayscale,
                        Depth = 16,
                    };
                    pages.Add(page);
                }
            }
        }

        pages[0].Comment = description;
        pages.Write(path, MagickFormat.Tiff);
    }
}
