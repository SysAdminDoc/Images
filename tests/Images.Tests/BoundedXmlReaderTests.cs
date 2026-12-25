using System.IO;
using System.Text;
using System.Xml;
using ImageMagick;
using Images.Services;

namespace Images.Tests;

public sealed class BoundedXmlReaderTests
{
    [Fact]
    public void Load_OrdinaryXmp_ReturnsDocument()
    {
        using var temp = TestDirectory.Create();
        var path = temp.WriteFile("photo.xmp", "<xmpmeta><rating>5</rating></xmpmeta>");

        var document = BoundedXmlReader.Load(path);

        Assert.Equal("xmpmeta", document.Root?.Name.LocalName);
        Assert.Equal("5", document.Root?.Element("rating")?.Value);
    }

    [Fact]
    public void Load_DtdDocument_RejectsEntityExpansion()
    {
        using var temp = TestDirectory.Create();
        var path = temp.WriteFile(
            "entities.xmp",
            "<!DOCTYPE x [<!ENTITY payload 'expanded'>]><x>&payload;</x>");

        Assert.Throws<XmlException>(() => BoundedXmlReader.Load(path));
    }

    [Fact]
    public void Load_OversizedDocument_RejectsBeforeParsing()
    {
        using var temp = TestDirectory.Create();
        var path = Path.Combine(temp.Path, "oversized.xmp");
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            stream.SetLength(BoundedXmlReader.MaxDocumentBytes + 1);

        Assert.Throws<InvalidDataException>(() => BoundedXmlReader.Load(path));
    }

    [Fact]
    public void Load_DeeplyNestedDocument_IsRefused()
    {
        using var temp = TestDirectory.Create();
        var allowed = temp.WriteFile("allowed.xmp", Nested("a", BoundedXmlReader.MaxDepth));
        var tooDeep = temp.WriteFile("deep.xmp", Nested("a", 100_000));

        Assert.NotNull(BoundedXmlReader.Load(allowed).Root);
        Assert.Throws<XmlException>(() => BoundedXmlReader.Load(tooDeep));
    }

    [Fact]
    public void PhotoDescription_DeeplyNestedPacket_ReadsAsNoDescription()
    {
        var packet =
            "<x:xmpmeta xmlns:x=\"adobe:ns:meta/\"><rdf:RDF xmlns:rdf=\"http://www.w3.org/1999/02/22-rdf-syntax-ns#\">"
            + "<rdf:Description xmlns:Iptc4xmpCore=\"http://iptc.org/std/Iptc4xmpCore/1.0/xmlns/\">"
            + "<Iptc4xmpCore:AltTextAccessibility><rdf:Alt>" + Nested("rdf:li", 100_000) + "</rdf:Alt>"
            + "</Iptc4xmpCore:AltTextAccessibility></rdf:Description></rdf:RDF></x:xmpmeta>";
        using var image = new MagickImage(MagickColors.Gray, 4, 4);
        image.SetProfile(new XmpProfile(Encoding.UTF8.GetBytes(packet)));

        Assert.Null(PhotoDescriptionReader.Read(image).AltText);
    }

    private static string Nested(string name, int levels)
        => string.Concat(Enumerable.Repeat($"<{name}>", levels)) + "x" + string.Concat(Enumerable.Repeat($"</{name}>", levels));
}
