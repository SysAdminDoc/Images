using System.IO;
using System.IO.Compression;
using ImageMagick;
using ImageMagick.Drawing;
using Images.Localization;
using Images.Services;

namespace Images.Tests;

// V140-365: a Krita .kra opens from the flattened mergedimage.png inside it.
public sealed class KritaDocumentTests
{
    [Fact]
    public void AKraFile_OpensAtItsCanvasSize_WithThePixelsOfItsFlattenedPicture()
    {
        using var temp = TestDirectory.Create();
        using var canvas = new MagickImage(MagickColors.Coral, 32, 24);
        canvas.Draw(new Drawables().FillColor(MagickColors.Navy).Rectangle(4, 4, 15, 11));
        var png = canvas.ToByteArray(MagickFormat.Png);
        var kra = WriteKra(temp.Path, "painting.kra", png);

        using var opened = MagickSafeReader.Read(kra);
        using var header = MagickSafeReader.Ping(kra);
        using var expected = new MagickImage(png);

        Assert.Equal((32u, 24u), (opened.Width, opened.Height));
        Assert.Equal((32u, 24u), (header.Width, header.Height));
        Assert.Equal(0, opened.Compare(expected, ErrorMetric.Absolute));
        Assert.True(SupportedImageFormats.IsSupportedExtension(".kra"));
    }

    [Fact]
    public void AKraFileWithoutItsFlattenedPicture_SaysItWasSavedWithoutAPreview()
    {
        using var temp = TestDirectory.Create();
        var kra = WriteKra(temp.Path, "layers-only.kra", mergedImage: null);

        var error = Assert.Throws<InvalidDataException>(() => MagickSafeReader.Read(kra));

        Assert.Equal(Strings.KritaSavedWithoutPreview, error.Message);
        Assert.Equal(Strings.FormatsDecodeKrita, SupportedImageFormats.SuggestionForDecodeFailure(".kra"));
    }

    // The layout Krita 5 writes: an uncompressed mimetype first, the document, then the flattened picture.
    private static string WriteKra(string folder, string name, byte[]? mergedImage)
    {
        var path = Path.Combine(folder, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        using (var mimetype = new StreamWriter(zip.CreateEntry("mimetype", CompressionLevel.NoCompression).Open()))
            mimetype.Write("application/x-krita");
        using (var document = new StreamWriter(zip.CreateEntry("maindoc.xml").Open()))
            document.Write("<?xml version=\"1.0\" encoding=\"UTF-8\"?><DOC><IMAGE width=\"32\" height=\"24\"/></DOC>");
        if (mergedImage is not null)
        {
            using var merged = zip.CreateEntry("mergedimage.png").Open();
            merged.Write(mergedImage);
        }

        return path;
    }
}
