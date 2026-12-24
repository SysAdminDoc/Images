using System.IO;
using System.Xml.Linq;
using Images.Services;

namespace Images.Tests;

public sealed class PhotoFlagServiceTests
{
    [Fact]
    public void Flags_RoundTripThroughTheSidecarOtherToolsRead()
    {
        using var temp = TestDirectory.Create();
        var photo = temp.WriteFile("IMG_0001.jpg");
        var sidecar = temp.WriteFile("IMG_0001.jpg.xmp", """
            <x:xmpmeta xmlns:x="adobe:ns:meta/">
              <rdf:RDF xmlns:rdf="http://www.w3.org/1999/02/22-rdf-syntax-ns#">
                <rdf:Description xmlns:MicrosoftPhoto="http://ns.microsoft.com/photo/1.0/" xmlns:dc="http://purl.org/dc/elements/1.1/" MicrosoftPhoto:Rating="25">
                  <dc:subject><rdf:Bag><rdf:li>beach</rdf:li></rdf:Bag></dc:subject>
                </rdf:Description>
              </rdf:RDF>
            </x:xmpmeta>
            """);
        var service = new PhotoFlagService(() => null);
        Assert.Equal(new PhotoFlags(2, null, PhotoPick.None), service.Read(photo));

        service.SetRating(photo, 4);
        service.SetLabel(photo, "red");
        Assert.Equal(new PhotoFlags(4, "Red", PhotoPick.Picked), service.TogglePick(photo));
        var picked = XDocument.Load(sidecar);
        Assert.Equal(4, XmpRating.Read(picked, minRating: -1));
        Assert.Equal("3", Attribute(picked, PhotoFlagSidecar.DigiKam + "PickLabel"));
        Assert.Equal("Red", Attribute(picked, PhotoFlagSidecar.Xmp + "Label"));
        Assert.Contains("beach", File.ReadAllText(sidecar), StringComparison.Ordinal);
        Assert.DoesNotContain("MicrosoftPhoto:Rating", File.ReadAllText(sidecar), StringComparison.Ordinal);

        Assert.Equal(new PhotoFlags(0, "Red", PhotoPick.Rejected), service.ToggleReject(photo));
        Assert.Equal(-1, XmpRating.Read(XDocument.Load(sidecar), minRating: -1));

        Assert.Equal(new PhotoFlags(3, "Red", PhotoPick.None), service.SetRating(photo, 3));
        Assert.Null(Attribute(XDocument.Load(sidecar), PhotoFlagSidecar.DigiKam + "PickLabel"));
        Assert.Equal(new PhotoFlags(3, null, PhotoPick.None), service.SetLabel(photo, null));
    }

    private static string? Attribute(XDocument document, XName name)
        => document.Descendants().Attributes(name).Select(attribute => attribute.Value).FirstOrDefault();
}
